using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>Manages refund creation and tracking via Mollie.</summary>
public partial class RefundService<TKey> : IRefundService<TKey> where TKey : IEquatable<TKey>
{
    private readonly CashierDbContext<TKey> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _dispatcher;
    private readonly CashierMollieOptions _options;
    private readonly ILogger<RefundService<TKey>> _logger;

    /// <summary>Creates a new RefundService.</summary>
    public RefundService(CashierDbContext<TKey> db, IMollieClientService mollieClient,
        ICashierEventDispatcher dispatcher, IOptions<CashierMollieOptions> options,
        ILogger<RefundService<TKey>> logger)
    {
        _db = db;
        _mollieClient = mollieClient;
        _dispatcher = dispatcher;
        _options = options.Value;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<Refund<TKey>> RefundAsync(Payment<TKey> payment, decimal? amount = null,
        string? description = null, CancellationToken ct = default)
    {
        decimal refundAmount = amount ?? payment.Amount;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refundAmount);

        string currency = payment.Currency;

        // Booked before Mollie is asked: Mollie can call the webhook before the call returns, and
        // the webhook takes every refunded amount it does not find here for one made elsewhere.
        var row = await _db.Payments.FirstOrDefaultAsync(p => p.Id == payment.Id, ct) ?? payment;
        await BookAsync(row, refundAmount, ct);
        payment.AmountRefunded = row.AmountRefunded;

        Mollie.Api.Models.Refund.Response.RefundResponse mollieRefund;
        try
        {
            mollieRefund = await _mollieClient.CreateRefundAsync(
                payment.MolliePaymentId, refundAmount, currency, description, ct);
        }
        catch (Exception ex)
        {
            await SettleFailedRefundAsync(row, refundAmount, ex);
            payment.AmountRefunded = row.AmountRefunded;
            throw;
        }

        var refund = new Refund<TKey>
        {
            OwnerId = payment.OwnerId,
            PaymentId = payment.Id,
            MollieRefundId = mollieRefund.Id,
            Status = mollieRefund.Status ?? "pending",
            Amount = refundAmount,
            Currency = currency,
            Description = description,
        };
        _db.Refunds.Add(refund);

        // Mollie has refunded: a caller that gives up now must not lose the record or the event. The
        // event goes through the outbox, so a throwing handler does not make this call throw (a
        // caller would take the refund for failed and pay it a second time).
        var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, TimeProvider.System);
        await outbox.RecordAsync(new RefundInitiated<TKey>(payment, refundAmount, currency, payment.OwnerId),
            $"RefundInitiated:{refund.MollieRefundId}", CancellationToken.None, withStateSave: true);
        await _db.SaveChangesAsync(CancellationToken.None);
        await PaymentEvents.DispatchAfterChargeAsync(outbox, _logger, payment.MolliePaymentId, CancellationToken.None);

        return refund;
    }

    /// <summary>Adds the amount to the stored total and saves.</summary>
    private async Task BookAsync(Payment<TKey> row, decimal amount, CancellationToken ct)
    {
        var entry = _db.Entry(row);
        if (entry.State == EntityState.Unchanged)
            await entry.ReloadAsync(ct);

        for (int attempt = 1; ; attempt++)
        {
            decimal before = row.AmountRefunded;
            if (before + amount > row.Amount)
                throw new CashierException(
                    $"Refund amount {amount} exceeds maximum refundable amount {row.Amount - before}.");

            row.AmountRefunded = before + amount;
            try
            {
                await _db.SaveChangesAsync(ct);
                return;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                await entry.ReloadAsync(ct);
            }
        }
    }

    /// <summary>
    /// Takes the booking back when no refund was made: Mollie refused (4xx other than 408 and 409),
    /// or the outcome is unknown, no other refund is booked without its record, and Mollie shows
    /// exactly the recorded refunds. In every other case the booking stays, so the amount is not
    /// refunded twice.
    /// </summary>
    private async Task SettleFailedRefundAsync(Payment<TKey> row, decimal amount, Exception error)
    {
        try
        {
            var entry = _db.Entry(row);
            int? status = error switch
            {
                Mollie.Api.Client.MollieApiException api => api.Details.Status,
                Testing.FakeMollieException fake => fake.Status,
                _ => null,
            };
            if (status is not (>= 400 and < 500 and not 408 and not 409))
            {
                var atMollie = await _mollieClient.GetPaymentAsync(row.MolliePaymentId, CancellationToken.None);
                await entry.ReloadAsync(CancellationToken.None);
                // Summed here: SQLite cannot sum decimals.
                var recorded = await _db.Refunds.Where(r => r.PaymentId == row.Id)
                    .Select(r => r.Amount).ToListAsync(CancellationToken.None);
                decimal confirmed = recorded.Sum();
                if (row.AmountRefunded != confirmed + amount || (atMollie.AmountRefunded?.Value ?? 0m) != confirmed)
                {
                    LogOutcomeUnknown(row.MolliePaymentId, amount, error);
                    return;
                }
            }

            for (int attempt = 1; ; attempt++)
            {
                await entry.ReloadAsync(CancellationToken.None);
                row.AmountRefunded = Math.Max(0m, row.AmountRefunded - amount);
                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    return;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 3)
                {
                }
            }
        }
        catch (Exception ex)
        {
            LogRollbackFailed(row.MolliePaymentId, amount, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A refund of {Amount} on payment {PaymentId} failed with an unknown outcome and stays booked "
            + "as refunded. Check it at Mollie.")]
    private partial void LogOutcomeUnknown(string paymentId, decimal amount, Exception exception);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A refund of {Amount} on payment {PaymentId} failed and its booking could not be taken back. "
            + "Check the payment at Mollie and its stored refunded amount.")]
    private partial void LogRollbackFailed(string paymentId, decimal amount, Exception exception);

    /// <inheritdoc />
    public Task<Refund<TKey>> RefundCompletelyAsync(Payment<TKey> payment, CancellationToken ct = default)
        => RefundAsync(payment, payment.Amount, null, ct);

    /// <inheritdoc />
    public async Task<Refund<TKey>?> GetRefundAsync(long refundId, CancellationToken ct = default)
        => await _db.Refunds.FindAsync(new object[] { refundId }, ct);

    /// <inheritdoc />
    public async Task<List<Refund<TKey>>> GetRefundsForPaymentAsync(long paymentId, CancellationToken ct = default)
        => await _db.Refunds.Where(r => r.PaymentId == paymentId).ToListAsync(ct);
}
