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
        decimal before = await BookAsync(row, refundAmount, ct);
        payment.AmountRefunded = row.AmountRefunded;

        Mollie.Api.Models.Refund.Response.RefundResponse mollieRefund;
        try
        {
            mollieRefund = await _mollieClient.CreateRefundAsync(
                payment.MolliePaymentId, refundAmount, currency, description, ct);
        }
        catch (Exception ex)
        {
            await SettleFailedRefundAsync(row, refundAmount, before, ex);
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

        await _db.SaveChangesAsync(ct);

        await _dispatcher.DispatchAsync(
            new RefundInitiated<TKey>(payment, refundAmount, currency, payment.OwnerId), ct);

        return refund;
    }

    /// <summary>Adds the amount to the stored total and saves. Returns the total before.</summary>
    private async Task<decimal> BookAsync(Payment<TKey> row, decimal amount, CancellationToken ct)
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
                return before;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                await entry.ReloadAsync(ct);
            }
        }
    }

    /// <summary>
    /// Takes the booking back when no refund was made: Mollie refused (4xx other than 408 and 409), or the
    /// outcome is unknown and Mollie shows nothing above the old total. When Mollie cannot be asked,
    /// the booking stays, so the amount is not refunded twice.
    /// </summary>
    private async Task SettleFailedRefundAsync(Payment<TKey> row, decimal amount, decimal before, Exception error)
    {
        try
        {
            int? status = error switch
            {
                Mollie.Api.Client.MollieApiException api => api.Details.Status,
                Testing.FakeMollieException fake => fake.Status,
                _ => null,
            };
            if (status is not (>= 400 and < 500 and not 408 and not 409))
            {
                var atMollie = await _mollieClient.GetPaymentAsync(row.MolliePaymentId, CancellationToken.None);
                if ((atMollie.AmountRefunded?.Value ?? 0m) > before)
                    return;
            }

            var entry = _db.Entry(row);
            await entry.ReloadAsync(CancellationToken.None);
            row.AmountRefunded = Math.Max(0m, row.AmountRefunded - amount);
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogBookingKept(row.MolliePaymentId, amount, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A refund of {Amount} on payment {PaymentId} failed with an unknown outcome and stays booked "
            + "as refunded. Check it at Mollie.")]
    private partial void LogBookingKept(string paymentId, decimal amount, Exception exception);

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
