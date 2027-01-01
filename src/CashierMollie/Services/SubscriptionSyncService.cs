using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Brings local subscriptions in line with Mollie. Mollie sends no webhook when it stops a
/// subscription itself, so this asks for each one. See <see cref="SubscriptionSyncOptions"/>.
/// </summary>
/// <remarks>
/// <c>canceled</c> and <c>completed</c> cancel the local subscription at the end of the paid cycle.
/// <c>suspended</c> pauses it, and a paused one that Mollie reports active again is resumed. Mollie
/// is only read, never changed. Every other status, and a lookup that fails, changes nothing.
/// <c>past_due</c> rows are left to dunning.
/// </remarks>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public partial class SubscriptionSyncService<TKey> where TKey : IEquatable<TKey>
{
    private readonly CashierDbContext<TKey> _db;
    private readonly IMollieClientService _mollie;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly CashierMollieOptions _options;
    private readonly ILogger<SubscriptionSyncService<TKey>> _logger;
    private readonly TimeProvider _time = TimeProvider.System;

    /// <summary>Initializes a new instance of <see cref="SubscriptionSyncService{TKey}"/>.</summary>
    public SubscriptionSyncService(CashierDbContext<TKey> db, IMollieClientService mollie,
        ICashierEventDispatcher eventDispatcher, IOptions<CashierMollieOptions> options,
        ILogger<SubscriptionSyncService<TKey>> logger)
    {
        _db = db;
        _mollie = mollie;
        _eventDispatcher = eventDispatcher;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>As the constructor without it, with the clock of the lifecycle and dunning.</summary>
    public SubscriptionSyncService(CashierDbContext<TKey> db, IMollieClientService mollie,
        ICashierEventDispatcher eventDispatcher, IOptions<CashierMollieOptions> options,
        ILogger<SubscriptionSyncService<TKey>> logger, TimeProvider time)
        : this(db, mollie, eventDispatcher, options, logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <summary>Runs one pass. Returns how many subscriptions it changed.</summary>
    public async Task<int> ProcessAsync(CancellationToken ct = default)
    {
        if (!_options.SubscriptionSync.Enabled || _options.BillingEngine != BillingEngineType.MollieNative)
            return 0;

        var ids = await _db.Subscriptions
            .Where(s => (s.Status == SubscriptionStatus.Active || s.Status == SubscriptionStatus.Paused)
                && s.EndsAt == null && s.MollieSubscriptionId != null && s.MollieCustomerId != null)
            .Select(s => s.Id)
            .ToListAsync(ct);

        int changed = 0;
        foreach (long id in ids)
        {
            try
            {
                if (await ProcessOneAsync(id, ct))
                    changed++;
            }
            catch (DbUpdateConcurrencyException)
            {
                // A webhook, a cancel or another instance was first; the next pass looks again.
                _db.ChangeTracker.Clear();
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogSubscriptionFailed(id, ex);
                _db.ChangeTracker.Clear();
            }
        }

        return changed;
    }

    private async Task<bool> ProcessOneAsync(long id, CancellationToken ct)
    {
        var subscription = await _db.Subscriptions.FindAsync([id], ct);
        if (subscription == null || !NativeSubscriptions.IsRegistered(subscription) || subscription.EndsAt.HasValue)
            return false;

        var atMollie = await _mollie.GetSubscriptionAsync(subscription.MollieCustomerId!,
            subscription.MollieSubscriptionId!, ct);
        string status = atMollie.Status?.ToLowerInvariant() ?? string.Empty;
        bool paused = subscription.Status == SubscriptionStatus.Paused;
        var now = _time.GetUtcNow();
        var outbox = new OutboxService<TKey>(_db, _eventDispatcher, _options.Outbox, _logger, _time);
        string key = FormattableString.Invariant($"{subscription.Id}:{subscription.MollieSubscriptionId}:{DateTimeOffset.UtcNow.UtcTicks}");

        if (status is "canceled" or "completed")
        {
            DateTimeOffset? paidUntil = subscription.CycleStartedAt is { } started
                ? NativeSubscriptions.CycleEnd(subscription, started, _options)
                : subscription.TrialEndsAt;
            // A paused one had no access and gets none back.
            subscription.EndsAt = !paused && paidUntil > now ? paidUntil : now;
            subscription.Status = SubscriptionStatus.Cancelled;
            await outbox.RecordAsync(new SubscriptionStoppedAtMollie<TKey>(subscription, status, subscription.OwnerId),
                $"SubscriptionStoppedAtMollie:{key}", ct, withStateSave: true);
            await outbox.RecordAsync(new SubscriptionCancelled<TKey>(subscription, subscription.OwnerId),
                $"SubscriptionCancelled:{key}", ct, withStateSave: true);
        }
        else if (status == "suspended" && !paused)
        {
            subscription.Status = SubscriptionStatus.Paused;
            await outbox.RecordAsync(new SubscriptionStoppedAtMollie<TKey>(subscription, status, subscription.OwnerId),
                $"SubscriptionStoppedAtMollie:{key}", ct, withStateSave: true);
        }
        else if (status == "active" && paused
            && await NativeSubscriptions.OutstandingAsync(_db, subscription.Id, ct) is { Count: > 0 } outstanding)
        {
            // A charge failed while it was paused (the webhook locks only active ones): the debt
            // locks it now, as it would have then.
            subscription.Status = SubscriptionStatus.PastDue;
            subscription.PastDueSince = _time.GetUtcNow();
            subscription.DunningRemindersSent = 0;
            bool neverPaid = !await _db.Payments.AnyAsync(
                p => p.SubscriptionId == subscription.Id && p.Status == "paid", ct);
            await outbox.RecordAsync(
                new SubscriptionPastDue<TKey>(subscription, outstanding[^1], subscription.OwnerId) { NeverPaid = neverPaid },
                $"SubscriptionPastDue:{key}", ct, withStateSave: true);
        }
        else if (status == "active" && paused)
        {
            subscription.Status = SubscriptionStatus.Active;
            await outbox.RecordAsync(new SubscriptionResumed<TKey>(subscription, subscription.OwnerId),
                $"SubscriptionResumed:{key}", ct, withStateSave: true);
        }
        else
        {
            return false;
        }

        await _db.SaveChangesAsync(ct);
        await outbox.DispatchRecordedAsync(ct);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Sync with Mollie failed for subscription {SubscriptionId}")]
    private partial void LogSubscriptionFailed(long subscriptionId, Exception ex);
}
