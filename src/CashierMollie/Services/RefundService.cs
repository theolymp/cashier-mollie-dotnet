using System.Security.Cryptography;
using System.Text;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RefundResponse = Mollie.Api.Models.Refund.Response.RefundResponse;

namespace CashierMollie.Services;

/// <summary>Manages refund creation and tracking via Mollie.</summary>
public partial class RefundService<TKey> : IRefundService<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>A request Mollie was asked about this recently may still be on its way.</summary>
    private static readonly TimeSpan ResendAfter = TimeSpan.FromMinutes(5);

    /// <summary>A request is sent this long after its claim at most (see <c>ChargeBuilder</c>).</summary>
    private static readonly TimeSpan SendWithin = TimeSpan.FromMinutes(1);

    /// <summary>After this long nothing is sent any more; a person decides.</summary>
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(24);

    private const int MaxKeyLength = 255;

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
    public async Task<Refund<TKey>> RefundAsync(Payment<TKey> payment, string idempotencyKey,
        decimal? amount = null, string? description = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(idempotencyKey.Length, MaxKeyLength, nameof(idempotencyKey));
        decimal refundAmount = amount ?? payment.Amount;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(refundAmount);
        RefuseTransaction();

        string keyHash = RefundRequests.Hash(idempotencyKey);
        var row = await _db.Payments.FirstOrDefaultAsync(p => p.Id == payment.Id, ct) ?? payment;
        var request = await FindAsync(payment.Id, keyHash, ct);
        if (request is null)
        {
            if (idempotencyKey.StartsWith(RefundRequests.ReservedPrefix, StringComparison.Ordinal))
                throw new ArgumentException(
                    $"Keys starting '{RefundRequests.ReservedPrefix}' belong to the library.", nameof(idempotencyKey));
            request = await CreateAsync(row, idempotencyKey, refundAmount, description, ct);
        }

        if (request.Amount != refundAmount || request.Currency != payment.Currency
            || request.Description != description)
        {
            throw new RefundConflictException(
                $"The key '{idempotencyKey}' was used on payment {payment.Id} for another amount or description.");
        }

        try
        {
            return await CompleteAsync(request, row, inJob: false, ct);
        }
        catch
        {
            Forget(request, row);
            throw;
        }
        finally
        {
            payment.AmountRefunded = row.AmountRefunded;
        }
    }

    /// <inheritdoc />
    public Task<Refund<TKey>> RefundCompletelyAsync(Payment<TKey> payment, string idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payment);
        return RefundAsync(payment, idempotencyKey, payment.Amount, null, ct);
    }

    /// <inheritdoc />
    public async Task<int> ResumePendingAsync(CancellationToken ct = default)
    {
        RefuseTransaction();
        var now = DateTimeOffset.UtcNow;
        // Compared here, not in the query: SQLite cannot compare DateTimeOffset.
        var open = await _db.RefundRequests.Where(r => r.MollieRefundId == null).ToListAsync(ct);
        int completed = 0;
        foreach (var request in open.OrderBy(r => r.Id))
        {
            ct.ThrowIfCancellationRequested();
            if (now - (request.SentAt ?? request.CreatedAt) < ResendAfter)
                continue;
            var payment = await _db.Payments.FirstOrDefaultAsync(p => p.Id == request.PaymentId, ct);
            if (payment is null)
                continue;
            try
            {
                await _db.Entry(request).ReloadAsync(ct);
                // Removed since the list was read: refused, or deleted by a person.
                if (_db.Entry(request).State == EntityState.Detached)
                    continue;
                await CompleteAsync(request, payment, inJob: true, ct);
                completed++;
            }
            catch (RefundPendingException ex)
            {
                Forget(request, payment);
                LogStillPending(request.IdempotencyKey, request.PaymentId, ex);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Forget(request, payment);
                LogResumeFailed(request.IdempotencyKey, request.PaymentId, ex);
            }
        }

        return completed;
    }

    // Inside a transaction the stored request would roll back with it, while the refund would not.
    private void RefuseTransaction()
    {
        if (_db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
        {
            throw new InvalidOperationException(
                "A refund cannot be made inside a database transaction: its record must be saved before Mollie is called.");
        }
    }

    private async Task<RefundRequest<TKey>?> FindAsync(long paymentId, string keyHash, CancellationToken ct)
    {
        var request = await _db.RefundRequests
            .FirstOrDefaultAsync(r => r.PaymentId == paymentId && r.KeyHash == keyHash, ct);
        if (request is null)
            return null;
        await _db.Entry(request).ReloadAsync(ct);
        return _db.Entry(request).State == EntityState.Detached ? null : request;
    }

    /// <summary>
    /// Drops what a failed step of this request left unsaved, so that no later save on this context
    /// writes it. Only the database decides what a repeat finds.
    /// </summary>
    private void Forget(RefundRequest<TKey> request, Payment<TKey> payment)
    {
        foreach (var added in _db.ChangeTracker.Entries<Refund<TKey>>()
                     .Where(e => e.State == EntityState.Added && e.Entity.PaymentId == payment.Id).ToList())
        {
            added.State = EntityState.Detached;
        }

        foreach (var added in _db.ChangeTracker.Entries<OutboxEvent>()
                     .Where(e => e.State == EntityState.Added
                         && e.Entity.DedupKey.EndsWith(request.Reference, StringComparison.Ordinal)).ToList())
        {
            added.State = EntityState.Detached;
        }

        var entry = _db.Entry(request);
        if (entry.State is not (EntityState.Unchanged or EntityState.Detached))
            entry.State = EntityState.Detached;
        RefundRequests.Unbook(_db, payment);
    }

    /// <summary>Stores the request and books its amount on the payment in one save.</summary>
    private async Task<RefundRequest<TKey>> CreateAsync(Payment<TKey> row, string idempotencyKey, decimal amount,
        string? description, CancellationToken ct)
    {
        var entry = _db.Entry(row);
        if (entry.State == EntityState.Unchanged)
            await entry.ReloadAsync(ct);

        for (int attempt = 1; ; attempt++)
        {
            if (row.AmountRefunded + amount > row.Amount)
                throw new CashierException(
                    $"Refund amount {amount} exceeds maximum refundable amount {row.Amount - row.AmountRefunded}.");

            var request = RefundRequests.Add(_db, row, idempotencyKey, amount, description);
            try
            {
                await _db.SaveChangesAsync(ct);
                return request;
            }
            catch (DbUpdateConcurrencyException) when (attempt < 3)
            {
                _db.Entry(request).State = EntityState.Detached;
                RefundRequests.Unbook(_db, row);
                await entry.ReloadAsync(ct);
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
            {
                RefundRequests.Unbook(_db, row);
                // The unique index: a concurrent call with this key stored its row first. Its
                // booking counts; ours must not be saved by a later save.
                _db.Entry(request).State = EntityState.Detached;
                await entry.ReloadAsync(ct);
                if (await FindAsync(row.Id, request.KeyHash, ct) is not { } winner)
                    throw;
                return winner;
            }
            catch
            {
                Forget(request, row);
                throw;
            }
        }
    }

    private async Task<Refund<TKey>> CompleteAsync(RefundRequest<TKey> request, Payment<TKey> payment,
        bool inJob, CancellationToken ct)
    {
        if (request.MollieRefundId is { } recorded)
            return await _db.Refunds.SingleAsync(r => r.MollieRefundId == recorded, ct);

        // Just stored and never sent: nothing can be at Mollie, send it. An older one is checked
        // like a sent one, as a person may have refunded it by hand meanwhile.
        if (request.SentAt is null && DateTimeOffset.UtcNow - request.CreatedAt < SendWithin)
            return await SendAsync(request, payment, first: true, inJob, ct);

        List<RefundResponse> listed;
        decimal refundedAtMollie;
        try
        {
            var atMollie = await _mollieClient.GetPaymentAsync(payment.MolliePaymentId, ct);
            refundedAtMollie = atMollie.AmountRefunded?.Value ?? 0m;
            // Listed after the payment was read: what its total counts is in the list.
            listed = await _mollieClient.ListRefundsAsync(payment.MolliePaymentId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Pending(request, "Mollie could not be asked about the refund", ex);
        }

        if (listed.FirstOrDefault(r => RefundRequests.Reference(r) == request.Reference) is { } found)
            return await RecordAsync(request, payment, found);

        var now = DateTimeOffset.UtcNow;
        if (now - request.SentAt < ResendAfter)
            throw Pending(request, "The refund may still be in progress");

        // Reported: a person may be acting on it, so it is only looked for from now on.
        if (request.ReportedAt is not null)
            throw Pending(request, "The refund was reported as unresolved and is not sent again");

        if (now - request.CreatedAt >= GiveUpAfter)
        {
            await ReportAsync(request, "Mollie lists no such refund a day after it was requested", ct);
            throw Pending(request, "The refund is too old to be sent again");
        }

        var unlisted = await RefundRequests.UnlistedAsync(_db, payment.Id, listed, ct);
        await _db.Entry(payment).ReloadAsync(ct);
        if (refundedAtMollie + unlisted > payment.AmountRefunded)
        {
            await ReportAsync(request,
                "Mollie shows more refunded on the payment than can be told apart from this request", ct);
            throw Pending(request, "Sending the refund again could pay it twice");
        }

        return await SendAsync(request, payment, first: request.SentAt is null, inJob, ct);
    }

    private async Task<Refund<TKey>> SendAsync(RefundRequest<TKey> request, Payment<TKey> payment, bool first,
        bool inJob, CancellationToken ct)
    {
        // Claimed before the call: of two instances only one saves, and only that one sends.
        var claimedAt = DateTimeOffset.UtcNow;
        request.SentAt = claimedAt;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _db.Entry(request).State = EntityState.Detached;
            throw Pending(request, "Another call is sending this refund", ex);
        }

        // Last thing before the call: whoever was held up since the claim must not send.
        if (DateTimeOffset.UtcNow - claimedAt >= SendWithin)
            throw Pending(request, "The refund was held up before it could be sent");

        RefundResponse response;
        try
        {
            using var keyScope = MollieIdempotency.Use("cashier-refund-" + request.Reference);
            response = await _mollieClient.CreateRefundAsync(payment.MolliePaymentId, request.Amount,
                request.Currency, request.Description,
                new Dictionary<string, string> { [RefundRequests.MetadataKey] = request.Reference }, ct);
        }
        // Only the first send: a refusal of a repeat can be caused by the first one having paid.
        catch (Exception ex) when (first && ManagedBillingEngine<TKey>.IsRefusal(ex))
        {
            // In the job nobody receives the exception, so the refusal is reported as an event.
            if (!await WithdrawAsync(request, payment, report: inJob))
                throw Pending(request, "Mollie refused the refund, but that could not be stored", ex);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogOutcomeUnknown(payment.MolliePaymentId, request.Amount, ex);
            throw Pending(request, "No answer from Mollie for the refund", ex);
        }

        return await RecordAsync(request, payment, response);
    }

    /// <summary>Mollie refused: removes the request and takes its booking back in one save.</summary>
    private async Task<bool> WithdrawAsync(RefundRequest<TKey> request, Payment<TKey> payment, bool report)
    {
        try
        {
            var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, TimeProvider.System);
            for (int attempt = 1; ; attempt++)
            {
                await _db.Entry(payment).ReloadAsync(CancellationToken.None);
                payment.AmountRefunded = Math.Max(0m, payment.AmountRefunded - request.Amount);
                _db.RefundRequests.Remove(request);
                if (report && attempt == 1)
                {
                    await outbox.RecordAsync(new RefundFailed<TKey>(payment, request.IdempotencyKey,
                            request.Amount, request.Currency, "refused", payment.OwnerId),
                        $"RefundFailed:{request.Reference}", CancellationToken.None, withStateSave: true);
                }

                try
                {
                    await _db.SaveChangesAsync(CancellationToken.None);
                    if (report)
                    {
                        await PaymentEvents.DispatchAfterChargeAsync(outbox, _logger, payment.MolliePaymentId,
                            CancellationToken.None);
                    }

                    return true;
                }
                catch (DbUpdateConcurrencyException) when (attempt < 3)
                {
                    _db.Entry(request).State = EntityState.Unchanged;
                }
            }
        }
        catch (Exception ex)
        {
            // The request stays; a resume sends it again and, if refused again, reports it.
            LogWithdrawFailed(payment.MolliePaymentId, request.Amount, ex);
            return false;
        }
    }

    /// <summary>Stores what Mollie holds for the request. Mollie has acted, so nothing cancels this.</summary>
    private async Task<Refund<TKey>> RecordAsync(RefundRequest<TKey> request, Payment<TKey> payment,
        RefundResponse response)
    {
        var none = CancellationToken.None;
        string status = response.Status ?? "pending";
        bool notPaid = status is "failed" or "canceled";
        for (int attempt = 1; ; attempt++)
        {
            var refund = new Refund<TKey>
            {
                OwnerId = payment.OwnerId,
                PaymentId = payment.Id,
                MollieRefundId = response.Id,
                Status = status,
                Amount = request.Amount,
                Currency = request.Currency,
                Description = request.Description,
            };
            _db.Refunds.Add(refund);
            request.MollieRefundId = response.Id;
            if (notPaid)
            {
                await _db.Entry(payment).ReloadAsync(none);
                payment.AmountRefunded = Math.Max(0m, payment.AmountRefunded - request.Amount);
            }

            // Through the outbox, so a throwing handler does not make the call throw (a caller
            // would take the refund for failed and pay it a second time).
            var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, TimeProvider.System);
            if (notPaid)
            {
                await outbox.RecordAsync(new RefundFailed<TKey>(payment, request.IdempotencyKey, request.Amount,
                        request.Currency, status, payment.OwnerId),
                    $"RefundFailed:{request.Reference}", none, withStateSave: true);
            }
            else
            {
                await outbox.RecordAsync(new RefundInitiated<TKey>(payment, request.Amount, request.Currency,
                        payment.OwnerId),
                    $"RefundInitiated:{request.Reference}", none, withStateSave: true);
            }

            try
            {
                await _db.SaveChangesAsync(none);
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                // Recorded by someone else meanwhile (return theirs), or the payment moved (again).
                _db.Entry(refund).State = EntityState.Detached;
                foreach (var added in _db.ChangeTracker.Entries<OutboxEvent>()
                             .Where(e => e.State == EntityState.Added).ToList())
                {
                    added.State = EntityState.Detached;
                }

                await _db.Entry(request).ReloadAsync(none);
                await _db.Entry(payment).ReloadAsync(none);
                if (await _db.Refunds.FirstOrDefaultAsync(r => r.MollieRefundId == response.Id, none) is { } theirs)
                    return theirs;
                continue;
            }

            await PaymentEvents.DispatchAfterChargeAsync(outbox, _logger, payment.MolliePaymentId, none);
            return refund;
        }
    }

    private static RefundPendingException Pending(RefundRequest<TKey> request, string reason, Exception? inner = null)
    {
        string message = $"{reason}. Refund '{request.IdempotencyKey}' on payment {request.PaymentId} stays booked; "
            + "repeat later with the same key.";
        return inner is null ? new RefundPendingException(message) : new RefundPendingException(message, inner);
    }

    private async Task ReportAsync(RefundRequest<TKey> request, string reason, CancellationToken ct)
    {
        if (request.ReportedAt is not null)
            return;
        LogUnresolved(request.IdempotencyKey, request.PaymentId, reason);
        try
        {
            request.ReportedAt = DateTimeOffset.UtcNow;
            var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, TimeProvider.System);
            await outbox.RecordAsync(new RefundUnresolved<TKey>(request.PaymentId, request.IdempotencyKey,
                    request.Reference, request.Amount, request.Currency, reason, request.OwnerId),
                $"RefundUnresolved:{request.Reference}", ct, withStateSave: true);
            await _db.SaveChangesAsync(ct);
            await outbox.DispatchRecordedAsync(ct, afterCharge: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogReportFailed(request.IdempotencyKey, ex);
        }
    }

    /// <inheritdoc />
    public async Task<Refund<TKey>?> GetRefundAsync(long refundId, CancellationToken ct = default)
        => await _db.Refunds.FindAsync(new object[] { refundId }, ct);

    /// <inheritdoc />
    public async Task<List<Refund<TKey>>> GetRefundsForPaymentAsync(long paymentId, CancellationToken ct = default)
        => await _db.Refunds.Where(r => r.PaymentId == paymentId).ToListAsync(ct);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "A refund of {Amount} on payment {PaymentId} has an unknown outcome and stays booked and open")]
    private partial void LogOutcomeUnknown(string paymentId, decimal amount, Exception exception);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Mollie refused a refund of {Amount} on payment {PaymentId}, but the request could not be removed")]
    private partial void LogWithdrawFailed(string paymentId, decimal amount, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Refund {Key} on payment {PaymentId} is still pending")]
    private partial void LogStillPending(string key, long paymentId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Resuming refund {Key} on payment {PaymentId} failed")]
    private partial void LogResumeFailed(string key, long paymentId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund {Key} on payment {PaymentId} needs a person: {Reason}")]
    private partial void LogUnresolved(string key, long paymentId, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Reporting refund {Key} as unresolved failed")]
    private partial void LogReportFailed(string key, Exception exception);
}

/// <summary>What the refund service, the engine and the webhook share about refund requests.</summary>
internal static class RefundRequests
{
    public const string ReservedPrefix = "cashier:";

    public const string MetadataKey = "cashier_refund";

    public static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    public static string? Reference(RefundResponse refund) =>
        MetadataJson.TryDeserialise(refund.Metadata, out var metadata) && metadata is not null
        && metadata.TryGetValue(MetadataKey, out var reference)
            ? reference
            : null;

    /// <summary>Adds a request and books its amount on the payment; the caller saves.</summary>
    public static RefundRequest<TKey> Add<TKey>(CashierDbContext<TKey> db, Payment<TKey> payment, string key,
        decimal amount, string? description) where TKey : IEquatable<TKey>
    {
        var request = new RefundRequest<TKey>
        {
            OwnerId = payment.OwnerId,
            PaymentId = payment.Id,
            IdempotencyKey = key,
            KeyHash = Hash(key),
            Reference = Guid.NewGuid().ToString("N"),
            Amount = amount,
            Currency = payment.Currency,
            Description = description,
        };
        db.RefundRequests.Add(request);
        payment.AmountRefunded += amount;
        return request;
    }

    /// <summary>Takes an unsaved booking off a tracked payment, without asking the database.</summary>
    public static void Unbook<TKey>(CashierDbContext<TKey> db, Payment<TKey> payment) where TKey : IEquatable<TKey>
    {
        var entry = db.Entry(payment);
        if (entry.State == EntityState.Detached)
            return;
        var refunded = entry.Property(p => p.AmountRefunded);
        refunded.CurrentValue = refunded.OriginalValue;
        refunded.IsModified = false;
    }

    /// <summary>The open amounts of a payment that are booked but not among Mollie's refunds.</summary>
    public static async Task<decimal> UnlistedAsync<TKey>(CashierDbContext<TKey> db, long paymentId,
        IReadOnlyCollection<RefundResponse> listed, CancellationToken ct) where TKey : IEquatable<TKey>
    {
        // Summed here: SQLite cannot sum decimals.
        var open = await db.RefundRequests.AsNoTracking()
            .Where(r => r.PaymentId == paymentId && r.MollieRefundId == null)
            .Select(r => new { r.Reference, r.Amount })
            .ToListAsync(ct);
        var known = listed.Select(Reference).ToHashSet();
        return open.Where(r => !known.Contains(r.Reference)).Sum(r => r.Amount);
    }
}
