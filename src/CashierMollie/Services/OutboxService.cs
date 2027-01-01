using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using CashierMollie.Data;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// The event outbox (<see cref="OutboxOptions"/>). The webhook records its events here and
/// dispatches them once they are stored; <see cref="ProcessAsync"/> dispatches again what failed.
/// Run by <see cref="OutboxBackgroundService{TKey}"/>; public so a consumer with its own scheduler
/// can call <see cref="ProcessAsync"/> instead.
/// </summary>
/// <remarks>
/// Delivery is at least once. An event is marked dispatched only after its handler returned, so a
/// process that dies in between dispatches it again. The same event recorded twice (same
/// <see cref="OutboxEvent.DedupKey"/>) is stored and dispatched once. Several instances can run
/// <see cref="ProcessAsync"/> at once: each row is claimed by saving it first (its
/// <c>RowVersion</c> is a concurrency token), and only the instance whose save went through
/// dispatches it.
/// </remarks>
public partial class OutboxService<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>How long an instance holds a row it is dispatching before another may take it.</summary>
    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private const int BatchSize = 100;
    private const int PurgeBatchSize = 500;
    private const int MaxPurgePages = 20;
    private const int MaxRetentionDays = 36500;
    private const int MaxErrorLength = 2000;

    private static readonly MethodInfo DispatchMethod =
        typeof(ICashierEventDispatcher).GetMethod(nameof(ICashierEventDispatcher.DispatchAsync))!;

    // Navigations are left out: they form cycles (order item -> subscription -> order items) and
    // are not part of what an event carries. An event's own entity properties are kept.
    private static readonly JsonSerializerOptions Json = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { DropNavigations } },
    };

    private readonly CashierDbContext<TKey> _db;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly OutboxOptions _options;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly List<Recorded> _recorded = [];
    private bool _storeUnavailable;

    /// <summary>An event of this call. <c>Row</c> is null when it is not stored (outbox off, or no table).</summary>
    private sealed class Recorded(OutboxEvent? row, object @event, bool withStateSave)
    {
        public OutboxEvent? Row { get; set; } = row;
        public object Event { get; } = @event;

        /// <summary>Recorded right before the save of the state it reports, and stored by that save.</summary>
        public bool WithStateSave { get; } = withStateSave;
    }

    /// <summary>Initializes a new instance of <see cref="OutboxService{TKey}"/>.</summary>
    public OutboxService(CashierDbContext<TKey> db, ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options, ILogger<OutboxService<TKey>> logger, TimeProvider time)
        : this(db, eventDispatcher, options.Value.Outbox, logger, time)
    {
    }

    internal OutboxService(CashierDbContext<TKey> db, ICashierEventDispatcher eventDispatcher,
        OutboxOptions options, ILogger logger, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);
        _db = db;
        _eventDispatcher = eventDispatcher;
        _options = options;
        _logger = logger;
        _time = time;
    }

    /// <summary>
    /// Records an event. Stored with the next <c>SaveChanges</c> on the context, so a caller that
    /// records before saving its own change stores both at once. Nothing is recorded when an event
    /// with the same <paramref name="dedupKey"/> is already stored. With the outbox off the event is
    /// only kept for <see cref="DispatchRecordedAsync"/>. <paramref name="withStateSave"/> says the
    /// caller saves the state this event reports right after: if that save fails, the event is dropped.
    /// </summary>
    internal async Task RecordAsync<TEvent>(TEvent @event, string dedupKey, CancellationToken ct,
        bool withStateSave = false)
        where TEvent : notnull
    {
        if (!_options.Enabled || _storeUnavailable)
        {
            _recorded.Add(new Recorded(null, @event, withStateSave));
            return;
        }

        bool stored;
        try
        {
            stored = await _db.OutboxEvents.AnyAsync(e => e.DedupKey == dedupKey, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Most likely the table is missing (not migrated yet). Fall back to dispatching this
            // call's events directly, as without the outbox, instead of failing after the state
            // was saved: a retry from Mollie would find nothing new and the events would be lost.
            LogStoreUnavailable(_logger, ex);
            _storeUnavailable = true;
            foreach (var recorded in _recorded.Where(r => r.Row != null && _db.Entry(r.Row).State == EntityState.Added))
            {
                _db.Entry(recorded.Row!).State = EntityState.Detached;
                recorded.Row = null;
            }

            _recorded.Add(new Recorded(null, @event, withStateSave));
            return;
        }

        if (stored || _recorded.Exists(r => r.Row?.DedupKey == dedupKey))
        {
            LogDuplicate(_logger, dedupKey);
            return;
        }

        var type = @event.GetType();
        var row = new OutboxEvent
        {
            EventType = (type.IsGenericType ? type.GetGenericTypeDefinition() : type).FullName!,
            Payload = JsonSerializer.Serialize(@event, type, Json),
            DedupKey = dedupKey,
            CreatedAt = _time.GetUtcNow(), // the purge compares it with this clock
            // Held by this call, which dispatches it right after saving; ProcessAsync takes it
            // only if this call never gets that far.
            LockedUntil = _time.GetUtcNow() + Lease,
        };
        _db.OutboxEvents.Add(row);
        _recorded.Add(new Recorded(row, @event, withStateSave));
    }

    /// <summary>How many events are held for dispatch; a mark for <see cref="DropRecordedSince"/>.</summary>
    internal int RecordedCount => _recorded.Count;

    /// <summary>
    /// Drops the events recorded after the mark, because the state they report was not saved.
    /// Detaching their rows alone would still leave them to be dispatched.
    /// </summary>
    internal void DropRecordedSince(int mark)
    {
        foreach (var dropped in _recorded.Skip(mark).Where(r => r.Row != null))
        {
            if (_db.Entry(dropped.Row!).State == EntityState.Added)
                _db.Entry(dropped.Row!).State = EntityState.Detached;
        }

        _recorded.RemoveRange(mark, _recorded.Count - mark);
    }

    /// <summary>
    /// Saves what was recorded and dispatches it, in the order recorded. A handler that throws is
    /// logged and its event tried again later; the events after it are dispatched anyway. With the
    /// outbox off or its table missing, dispatches directly and lets the exception through, as before.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="afterCharge">
    /// Called after a charge: with the outbox off, a throwing handler is logged and the events after
    /// it are still dispatched, as the caller must not see an exception for a charge that went through.
    /// </param>
    internal async Task DispatchRecordedAsync(CancellationToken ct, bool afterCharge = false)
    {
        var recorded = _recorded.ToList();
        _recorded.Clear();

        if (!_options.Enabled || _storeUnavailable)
        {
            foreach (var r in recorded)
            {
                if (!afterCharge)
                {
                    await DispatchAsync(r.Event, ct);
                    continue;
                }

                try
                {
                    await DispatchAsync(r.Event, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogDirectDispatchFailed(_logger, r.Event.GetType().Name, ex);
                }
            }

            return;
        }

        if (recorded.Count == 0)
            return;

        // A row stored with an earlier save of this call holds the state of that save; the event
        // dispatched below holds the state now. Stored again as dispatched, so a redelivery
        // reports what the live dispatch did, and its lease starts now, not at that earlier save.
        var leaseUntil = _time.GetUtcNow() + Lease;
        foreach (var r in recorded)
        {
            var type = r.Event.GetType();
            var payload = JsonSerializer.Serialize(r.Event, type, Json);
            if (r.Row!.Payload != payload)
                r.Row.Payload = payload;
            r.Row.LockedUntil = leaseUntil;
        }

        // Not cancelled with the request: the state these events report is already saved.
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch
        {
            // Unsaved rows left tracked would fail every later save on this context.
            foreach (var r in recorded.Where(r => r.Row != null && _db.Entry(r.Row).State == EntityState.Added))
                _db.Entry(r.Row!).State = EntityState.Detached;
            throw;
        }
        foreach (var r in recorded)
            await DeliverAsync(r.Row!, r.Event, ct);
    }

    /// <summary>
    /// Called when processing threw after events were recorded. Stores those whose state was
    /// saved, for <see cref="ProcessAsync"/> to dispatch; drops those whose state save failed, and
    /// discards the call's other unsaved changes. Never throws: the caller rethrows its own exception.
    /// </summary>
    internal async Task SaveAfterFailureAsync()
    {
        var recorded = _recorded.ToList();
        _recorded.Clear();
        if (!_options.Enabled || _storeUnavailable || recorded.Count == 0)
            return;

        try
        {
            foreach (var r in recorded)
            {
                var entry = _db.Entry(r.Row!);
                if (r.WithStateSave && entry.State == EntityState.Added)
                    entry.State = EntityState.Detached; // its state was not saved
                else
                    r.Row!.LockedUntil = null; // due now: this call will not dispatch it
            }

            DiscardPendingChanges();
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSaveAfterFailureFailed(_logger, ex);
        }
    }

    /// <summary>
    /// One pass over the events whose dispatch failed or was never finished: each due one is
    /// claimed, dispatched and marked. Returns how many went through.
    /// </summary>
    public async Task<int> ProcessAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled)
            return 0;

        // The due time is compared here, not in SQL: SQLite cannot compare DateTimeOffset. Paged
        // by id, so rows that are not due yet do not hide the ones behind them.
        var now = _time.GetUtcNow();
        int dispatched = 0;
        long after = 0;
        List<OutboxEvent> page;
        do
        {
            page = await _db.OutboxEvents
                .Where(e => e.DispatchedAt == null && e.Attempts < _options.MaxAttempts && e.Id > after)
                .OrderBy(e => e.Id)
                .Take(BatchSize)
                .ToListAsync(ct);
            if (page.Count > 0)
                after = page[^1].Id;
            dispatched += await ProcessPageAsync(page, now, ct);
        }
        while (page.Count == BatchSize);

        return dispatched;
    }

    /// <summary>
    /// Deletes events dispatched more than <see cref="OutboxOptions.RetentionDays"/> days ago, at
    /// most 10,000 per call, oldest first. Events not dispatched stay. Returns how many were deleted.
    /// </summary>
    /// <exception cref="InvalidOperationException"><see cref="OutboxOptions.RetentionDays"/> is below 1.</exception>
    public async Task<int> PurgeAsync(CancellationToken ct = default)
    {
        if (!_options.Enabled || _options.RetentionDays is not { } days)
            return 0;
        if (days is < 1 or > MaxRetentionDays)
        {
            throw new InvalidOperationException(
                "CashierMollie:Outbox:RetentionDays must be between 1 and 36500, or null to keep dispatched events.");
        }

        // Compared here, not in SQL: SQLite cannot compare DateTimeOffset. Ids grow with time, so
        // the scan stops at the first page that reaches rows created after the cut-off.
        var cutoff = _time.GetUtcNow().AddDays(-days);
        int deleted = 0;
        long after = 0;
        for (int pages = 0; pages < MaxPurgePages; pages++)
        {
            var page = await _db.OutboxEvents.AsNoTracking()
                .Where(e => e.DispatchedAt != null && e.Id > after)
                .OrderBy(e => e.Id)
                .Take(PurgeBatchSize)
                .Select(e => new { e.Id, e.DispatchedAt, e.CreatedAt, e.RowVersion })
                .ToListAsync(ct);
            if (page.Count == 0)
                break;
            after = page[^1].Id;

            var expired = page.Where(e => e.DispatchedAt <= cutoff).ToList();
            var removed = new List<OutboxEvent>(expired.Count);
            foreach (var e in expired)
            {
                var row = _db.OutboxEvents.Local.FirstOrDefault(l => l.Id == e.Id)
                    ?? _db.OutboxEvents.Attach(new OutboxEvent
                    {
                        Id = e.Id, RowVersion = e.RowVersion, EventType = "", Payload = "", DedupKey = "",
                    }).Entity;
                _db.OutboxEvents.Remove(row);
                removed.Add(row);
            }

            try
            {
                await _db.SaveChangesAsync(ct);
                deleted += expired.Count;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Only what this call removed is let go, so a later save on a shared context does
                // not retry it. A conflict means another instance deleted or claimed a row first:
                // this page's rest goes on the next pass, the next pages are still tried.
                foreach (var row in removed)
                    _db.Entry(row).State = EntityState.Detached;
                if (ex is not DbUpdateConcurrencyException)
                    throw;
                LogPurgeConflict(_logger, ex);
            }

            if (page.Count < PurgeBatchSize || page[^1].CreatedAt > cutoff)
                break;
        }

        return deleted;
    }

    private async Task<int> ProcessPageAsync(List<OutboxEvent> page, DateTimeOffset now, CancellationToken ct)
    {
        int dispatched = 0;
        foreach (var row in page.Where(r => r.LockedUntil is not { } until || until <= now))
        {
            try
            {
                row.LockedUntil = now + Lease;
                await _db.SaveChangesAsync(ct); // the claim: only one instance gets past this
            }
            catch (DbUpdateConcurrencyException)
            {
                _db.Entry(row).State = EntityState.Detached;
                continue;
            }

            object @event;
            try
            {
                @event = Deserialize(row);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Cannot become readable by waiting: give it up now.
                row.Attempts = _options.MaxAttempts;
                row.LastError = Shorten(ex);
                row.LockedUntil = null;
                await SaveBookkeepingAsync(row);
                LogGivenUp(_logger, row.Id, row.EventType, row.Attempts, ex);
                continue;
            }

            if (await DeliverAsync(row, @event, ct))
                dispatched++;
        }

        return dispatched;
    }

    private async Task<bool> DeliverAsync(OutboxEvent row, object @event, CancellationToken ct)
    {
        try
        {
            await DispatchAsync(@event, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // What the failed handler left unsaved on the shared context is not committed with
            // the bookkeeping, and cannot make that save fail.
            DiscardPendingChanges();
            row.Attempts++;
            row.LastError = Shorten(ex);
            row.LockedUntil = _time.GetUtcNow() + Backoff(row.Attempts);
            await SaveBookkeepingAsync(row);
            if (row.Attempts >= _options.MaxAttempts)
                LogGivenUp(_logger, row.Id, row.EventType, row.Attempts, ex);
            else
                LogDispatchFailed(_logger, row.Id, row.EventType, row.Attempts, ex);
            return false;
        }

        row.DispatchedAt = _time.GetUtcNow();
        row.LockedUntil = null;
        return await SaveBookkeepingAsync(row);
    }

    /// <summary>
    /// Saves a row's delivery state. Not cancelled with the caller, and never throws: a row whose
    /// state cannot be saved (another instance took it over after its lease, or the save failed)
    /// is dispatched again later, which at-least-once allows.
    /// </summary>
    private async Task<bool> SaveBookkeepingAsync(OutboxEvent row)
    {
        try
        {
            await _db.SaveChangesAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogBookkeepingFailed(_logger, row.Id, ex);
            DiscardPendingChanges();
            _db.Entry(row).State = EntityState.Detached;
            return false;
        }
    }

    private void DiscardPendingChanges()
    {
        foreach (var entry in _db.ChangeTracker.Entries()
                     .Where(e => e.Entity is not OutboxEvent
                         && e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                     .ToList())
        {
            entry.State = EntityState.Detached;
        }
    }

    private Task DispatchAsync(object @event, CancellationToken ct) =>
        (Task)DispatchMethod.MakeGenericMethod(@event.GetType()).Invoke(_eventDispatcher, [@event, ct])!;

    /// <summary>One minute, doubling per failed attempt, at most one hour.</summary>
    internal static TimeSpan Backoff(int attempts) =>
        TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, Math.Clamp(attempts - 1, 0, 6))));

    private static object Deserialize(OutboxEvent row)
    {
        // Only event types of this library: the type name comes from a table, not from code.
        const string eventNamespace = "CashierMollie.Events.";
        var type = row.EventType.StartsWith(eventNamespace, StringComparison.Ordinal)
            ? typeof(OutboxService<>).Assembly.GetType(row.EventType, throwOnError: false)
            : null;
        // Exactly the stored name: no closed generic or assembly-qualified name sneaks past the prefix.
        if (type == null || type.FullName != row.EventType)
            throw new InvalidOperationException($"Unknown event type '{row.EventType}'.");
        if (type.IsGenericTypeDefinition)
            type = type.MakeGenericType(typeof(TKey));

        return JsonSerializer.Deserialize(row.Payload, type, Json)
            ?? throw new InvalidOperationException("The payload is null.");
    }

    private static readonly HashSet<Type> EntityDefinitions =
    [
        typeof(Subscription<>), typeof(Payment<>), typeof(Order<>), typeof(OrderItem<>),
        typeof(Credit<>), typeof(Refund<>), typeof(RedeemedCoupon<>),
    ];

    /// <summary>A type mapped by <see cref="CashierDbContext{TKey}"/>; other model types (results, prices) are plain data.</summary>
    private static bool IsEntity(Type type) =>
        type == typeof(OutboxEvent) || (type.IsGenericType && EntityDefinitions.Contains(type.GetGenericTypeDefinition()));

    // Only on entities, and only their navigations. A result record such as UpgradeResult carries
    // entities and other model types as its content: dropping those left its constructor without
    // parameters to bind, so the event could never be dispatched again.
    private static void DropNavigations(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object || !IsEntity(info.Type))
            return;

        for (int i = info.Properties.Count - 1; i >= 0; i--)
        {
            var property = info.Properties[i].PropertyType;
            bool isCollection = property.IsGenericType && property.GetGenericArguments().Any(IsEntity);
            if (IsEntity(property) || isCollection)
                info.Properties.RemoveAt(i);
        }
    }

    private static string Shorten(Exception ex)
    {
        string text = $"{ex.GetType().FullName}: {ex.Message}";
        return text.Length <= MaxErrorLength ? text : text[..MaxErrorLength];
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Handler for {EventType} failed; with the outbox off it is not dispatched again")]
    private static partial void LogDirectDispatchFailed(ILogger logger, string eventType, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Event {DedupKey} is already in the outbox; not recorded again")]
    private static partial void LogDuplicate(ILogger logger, string dedupKey);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "The outbox table cannot be read (not migrated?); this webhook call dispatches its events directly, without retry")]
    private static partial void LogStoreUnavailable(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Outbox purge met a row another instance deleted; it continues next pass")]
    private static partial void LogPurgeConflict(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Storing the recorded events after a failed webhook call failed")]
    private static partial void LogSaveAfterFailureFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The delivery state of outbox event {OutboxEventId} could not be saved; it may be dispatched again")]
    private static partial void LogBookkeepingFailed(ILogger logger, long outboxEventId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Outbox event {OutboxEventId} ({EventType}) failed on attempt {Attempts}; it is tried again later")]
    private static partial void LogDispatchFailed(ILogger logger, long outboxEventId, string eventType, int attempts, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Outbox event {OutboxEventId} ({EventType}) was given up after {Attempts} attempts; it stays in cashier_outbox_events")]
    private static partial void LogGivenUp(ILogger logger, long outboxEventId, string eventType, int attempts, Exception ex);
}
