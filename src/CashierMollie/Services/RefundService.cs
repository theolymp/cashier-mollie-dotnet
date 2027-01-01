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
    private readonly TimeProvider _time = TimeProvider.System;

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

    /// <summary>
    /// As the constructor without it, with the clock of refund requests: when one was stored, sent,
    /// reported and discarded, and how old it is before it is sent again or given up.
    /// </summary>
    public RefundService(CashierDbContext<TKey> db, IMollieClientService mollieClient,
        ICashierEventDispatcher dispatcher, IOptions<CashierMollieOptions> options,
        ILogger<RefundService<TKey>> logger, TimeProvider time)
        : this(db, mollieClient, dispatcher, options, logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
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

        if (request.DiscardedAt is not null && request.MollieRefundId is null)
        {
            throw new RefundConflictException(
                $"The refund '{idempotencyKey}' on payment {payment.Id} was discarded; use a new key.");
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
        var now = _time.GetUtcNow();
        // Compared here, not in the query: SQLite cannot compare DateTimeOffset.
        var open = await _db.RefundRequests.Where(r => r.MollieRefundId == null && r.DiscardedAt == null)
            .ToListAsync(ct);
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
                // Removed or discarded since the list was read.
                if (_db.Entry(request).State == EntityState.Detached || request.DiscardedAt is not null)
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

        var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, _time);
        await RefundRequests.SyncStatusesAsync(_db, _mollieClient, outbox, _logger, paymentId: null, ct);
        return completed;
    }

    /// <inheritdoc />
    public async Task<Refund<TKey>?> DiscardPendingAsync(Payment<TKey> payment, string idempotencyKey,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(payment);
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        RefuseTransaction();
        var row = await _db.Payments.FirstOrDefaultAsync(p => p.Id == payment.Id, ct)
            ?? throw new CashierException($"Payment {payment.Id} is not stored.");
        var request = await FindAsync(row.Id, RefundRequests.Hash(idempotencyKey), ct)
            ?? throw new CashierException($"Payment {row.Id} has no refund '{idempotencyKey}'.");
        if (request.MollieRefundId is not null)
            return await CompleteAsync(request, row, inJob: false, ct);
        if (request.DiscardedAt is not null)
            return null;
        if (request.ReportedAt is null)
        {
            throw new CashierException(
                $"Refund '{idempotencyKey}' was not reported as unresolved yet; only such a refund can be discarded.");
        }

        List<RefundResponse> listed;
        try
        {
            listed = await _mollieClient.ListRefundsAsync(row.MolliePaymentId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Pending(request, "Mollie could not be asked about the refund", ex);
        }

        try
        {
            if (listed.FirstOrDefault(r => RefundRequests.Reference(r) == request.Reference) is { } found)
                return await RecordAsync(request, row, found);

            await _db.Entry(row).ReloadAsync(ct);
            row.AmountRefunded = Math.Max(0m, row.AmountRefunded - request.Amount);
            request.DiscardedAt = _time.GetUtcNow();
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // Left as modified, the payment would fail a later save on this context.
                await _db.Entry(row).ReloadAsync(ct);
                throw Pending(request, "The refund or its payment changed meanwhile", ex);
            }

            return null;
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

            var request = RefundRequests.Add(_db, row, idempotencyKey, amount, description, _time.GetUtcNow());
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

        // Just stored and never sent: nothing can be at Mollie, send it. An older one is looked up
        // first, as a person may have refunded it by hand meanwhile.
        if (request.SentAt is null && _time.GetUtcNow() - request.CreatedAt < SendWithin)
            return await SendAsync(request, payment, inJob, ct);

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

        var now = _time.GetUtcNow();
        if (now - request.SentAt < ResendAfter)
            throw Pending(request, "The refund may still be in progress");

        // Reported: a person may be acting on it, so it is only looked for from now on.
        if (request.ReportedAt is not null)
            throw Pending(request, "The refund was reported as unresolved and is not sent");

        if (now - (request.SentAt ?? request.CreatedAt) >= GiveUpAfter)
        {
            await ReportAsync(request, "Mollie lists no such refund a day after it was requested", ct);
            throw Pending(request, "The refund is too old to be sent");
        }

        var unlisted = await RefundRequests.UnlistedAsync(_db, payment.Id, listed, ct);
        await _db.Entry(payment).ReloadAsync(ct);
        if (refundedAtMollie + unlisted > payment.AmountRefunded)
        {
            await ReportAsync(request,
                "Mollie shows more refunded on the payment than can be told apart from this request", ct);
            throw Pending(request, "Sending the refund could pay it twice");
        }

        // Sent at most once: a sender held up for longer than Mollie keeps the Idempotency-Key
        // could still deliver its request, and a second one would then pay again.
        if (request.SentAt is not null)
            throw Pending(request, "The refund was sent once and is not sent again; Mollie does not list it");

        return await SendAsync(request, payment, inJob, ct);
    }

    private async Task<Refund<TKey>> SendAsync(RefundRequest<TKey> request, Payment<TKey> payment,
        bool inJob, CancellationToken ct)
    {
        // Claimed before the call: of two instances only one saves, and only that one sends.
        var claimedAt = _time.GetUtcNow();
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
        if (ct.IsCancellationRequested || _time.GetUtcNow() - claimedAt >= SendWithin)
        {
            await ReleaseClaimAsync(request);
            ct.ThrowIfCancellationRequested();
            throw Pending(request, "The refund was held up before it could be sent");
        }

        RefundResponse response;
        try
        {
            using var keyScope = MollieIdempotency.Use("cashier-refund-" + request.Reference);
            response = await _mollieClient.CreateRefundAsync(payment.MolliePaymentId, request.Amount,
                request.Currency, request.Description,
                new Dictionary<string, string> { [RefundRequests.MetadataKey] = request.Reference }, ct);
        }
        catch (Exception ex) when (ManagedBillingEngine<TKey>.IsRefusal(ex))
        {
            // In the job nobody receives the exception, so the refusal is reported as an event.
            if (!await WithdrawAsync(request, payment, report: inJob))
                throw Pending(request, "Mollie refused the refund, but that could not be stored", ex);
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && WasNotTaken(ex))
        {
            await ReleaseClaimAsync(request);
            throw Pending(request, "Mollie did not take the refund", ex);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogOutcomeUnknown(payment.MolliePaymentId, request.Amount, ex);
            throw Pending(request, "No answer from Mollie for the refund", ex);
        }

        return await RecordAsync(request, payment, response);
    }

    // Certain that nothing was processed: rejected credentials, a rate limit, or no connection.
    private static bool WasNotTaken(Exception ex) => ex switch
    {
        _ when MollieCredentialsRejectedException.IsRejection(ex) => true,
        Mollie.Api.Client.MollieApiException { Details.Status: 429 } => true,
        Testing.FakeMollieException { Status: 429 } => true,
        HttpRequestException
        {
            HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError
        } => true,
        _ => false,
    };

    /// <summary>Lets the request be sent later. Only for a call known to have changed nothing.</summary>
    private async Task ReleaseClaimAsync(RefundRequest<TKey> request)
    {
        try
        {
            request.SentAt = null;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // It stays claimed: never sent again, reported after a day.
            _db.Entry(request).State = EntityState.Detached;
            LogReleaseFailed(request.IdempotencyKey, ex);
        }
    }

    /// <summary>Mollie refused: removes the request and takes its booking back in one save.</summary>
    private async Task<bool> WithdrawAsync(RefundRequest<TKey> request, Payment<TKey> payment, bool report)
    {
        try
        {
            var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, _time);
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
            // The request stays claimed: it is not sent again and is reported after a day.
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
            // A discarded request whose refund exists after all: its booking has to come back.
            if (request.DiscardedAt is not null && !notPaid)
            {
                await _db.Entry(payment).ReloadAsync(none);
                payment.AmountRefunded = await BookedWithAsync(request, payment, response);
                LogDiscardedButPaid(request.IdempotencyKey, request.PaymentId);
            }

            // A discarded request's booking was released when it was discarded.
            if (notPaid && request.DiscardedAt is null)
            {
                await _db.Entry(payment).ReloadAsync(none);
                payment.AmountRefunded = Math.Max(0m, payment.AmountRefunded - request.Amount);
            }

            // Through the outbox, so a throwing handler does not make the call throw (a caller
            // would take the refund for failed and pay it a second time).
            var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, _time);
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

    /// <summary>
    /// The refunded amount of a payment once a discarded request turns out to be paid. The webhook
    /// may have booked that refund already, as one made elsewhere, so it is not simply added.
    /// </summary>
    private async Task<decimal> BookedWithAsync(RefundRequest<TKey> request, Payment<TKey> payment,
        RefundResponse response)
    {
        var none = CancellationToken.None;
        try
        {
            var listed = (await _mollieClient.ListRefundsAsync(payment.MolliePaymentId, none)).ToList();
            decimal total = request.Amount
                + listed.Where(r => r.Id != response.Id && r.Status is not ("failed" or "canceled"))
                    .Sum(r => r.Amount.Value)
                + await RefundRequests.UnlistedAsync(_db, payment.Id, listed, none);
            return Math.Max(payment.AmountRefunded, Math.Min(payment.Amount, total));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Rather too much booked than too little: the money is gone.
            LogListForBookingFailed(request.IdempotencyKey, ex);
            return Math.Min(payment.Amount, payment.AmountRefunded + request.Amount);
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
            request.ReportedAt = _time.GetUtcNow();
            var outbox = new OutboxService<TKey>(_db, _dispatcher, _options.Outbox, _logger, _time);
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

    [LoggerMessage(Level = LogLevel.Error, Message = "Refund {Key} could not be released for a later send")]
    private partial void LogReleaseFailed(string key, Exception exception);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Refund {Key} on payment {PaymentId} was discarded but Mollie made it; it is recorded and booked again")]
    private partial void LogDiscardedButPaid(string key, long paymentId);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Listing refunds to book discarded refund {Key} failed; its amount is added as it is")]
    private partial void LogListForBookingFailed(string key, Exception exception);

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
        decimal amount, string? description, DateTimeOffset now) where TKey : IEquatable<TKey>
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
            CreatedAt = now,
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
            .Where(r => r.PaymentId == paymentId && r.MollieRefundId == null && r.DiscardedAt == null)
            .Select(r => new { r.Reference, r.Amount })
            .ToListAsync(ct);
        var known = listed.Select(Reference).ToHashSet();
        return open.Where(r => !known.Contains(r.Reference)).Sum(r => r.Amount);
    }

    /// <summary>
    /// Asks Mollie about recorded refunds that were not final, and releases the booking of one that
    /// failed or was canceled. Only refunds this library requested: older rows may have been
    /// corrected by hand.
    /// </summary>
    public static async Task SyncStatusesAsync<TKey>(CashierDbContext<TKey> db, IMollieClientService mollie,
        OutboxService<TKey> outbox, ILogger logger, long? paymentId, CancellationToken ct)
        where TKey : IEquatable<TKey>
    {
        var open = await db.Refunds
            .Where(r => (r.Status == "queued" || r.Status == "pending" || r.Status == "processing")
                && (paymentId == null || r.PaymentId == paymentId)
                && db.RefundRequests.Any(q => q.MollieRefundId == r.MollieRefundId))
            .ToListAsync(ct);
        foreach (var refund in open)
        {
            ct.ThrowIfCancellationRequested();
            var payment = await db.Payments.FirstOrDefaultAsync(p => p.Id == refund.PaymentId, ct);
            if (payment is null)
                continue;
            RefundResponse atMollie;
            try
            {
                atMollie = await mollie.GetRefundAsync(payment.MolliePaymentId, refund.MollieRefundId, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Also a refund Mollie no longer knows: that proves nothing, so it stays counted.
                RefundSyncLog.Failed(logger, refund.MollieRefundId, ex);
                continue;
            }

            // Read again after Mollie answered: another instance may have released it.
            await db.Entry(refund).ReloadAsync(ct);
            await db.Entry(payment).ReloadAsync(ct);
            if (atMollie?.Status is not { } status || refund.Status == status
                || refund.Status is not ("queued" or "pending" or "processing"))
            {
                continue;
            }

            bool failed = status is "failed" or "canceled";
            // Loaded before anything changes, so that a failure here leaves nothing behind.
            var request = failed
                ? await db.RefundRequests.AsNoTracking()
                    .FirstAsync(q => q.MollieRefundId == refund.MollieRefundId, ct)
                : null;
            int mark = outbox.RecordedCount;
            bool saved = false;
            try
            {
                refund.Status = status;
                if (request is not null)
                {
                    payment.AmountRefunded = Math.Max(0m, payment.AmountRefunded - refund.Amount);
                    await outbox.RecordAsync(new RefundFailed<TKey>(payment, request.IdempotencyKey, refund.Amount,
                            refund.Currency, status, payment.OwnerId),
                        $"RefundFailed:{request.Reference}", ct, withStateSave: true);
                }

                await db.SaveChangesAsync(ct);
                saved = true;
            }
            catch (DbUpdateException ex)
            {
                // Changed meanwhile: the next pass or webhook looks again.
                RefundSyncLog.Failed(logger, refund.MollieRefundId, ex);
            }
            finally
            {
                if (!saved)
                {
                    // Nothing of an unsaved release may reach a later save, or be reported.
                    outbox.DropRecordedSince(mark);
                    var entry = db.Entry(refund);
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    Unbook(db, payment);
                }
            }

            if (!saved)
            {
                await db.Entry(refund).ReloadAsync(ct);
                await db.Entry(payment).ReloadAsync(ct);
                continue;
            }

            if (failed)
            {
                await PaymentEvents.DispatchAfterChargeAsync(outbox, logger, payment.MolliePaymentId,
                    CancellationToken.None);
            }
        }
    }
}

internal static partial class RefundSyncLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "The status of refund {RefundId} could not be updated")]
    public static partial void Failed(ILogger logger, string refundId, Exception exception);
}
