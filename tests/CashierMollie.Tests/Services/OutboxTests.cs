using System.Data.Common;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mollie.Api.Models.Payment.Response;
using NSubstitute;

namespace CashierMollie.Tests.Services;

/// <summary>
/// The webhook's event outbox: a handler that throws does not lose the events after it, its own
/// event is dispatched again later, and an event stored twice is dispatched once. Each scenario
/// runs on InMemory and, where it matters, on PostgreSQL.
/// </summary>
public sealed class OutboxTests
{
    private readonly SharedDb _shared = new();
    private Func<CashierDbContext<string>> _newContext;
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _events = Substitute.For<ICashierEventDispatcher>();
    private readonly CashierMollieOptions _options = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2030, 1, 1, 12, 0, 0, TimeSpan.Zero));

    public OutboxTests() => _newContext = () => _shared.NewContext();

    private sealed class SharedDb
    {
        private readonly string _name = Guid.NewGuid().ToString();

        public CashierDbContext<string> NewContext(params IInterceptor[] interceptors) => new(
            new DbContextOptionsBuilder<CashierDbContext<string>>().UseInMemoryDatabase(_name)
                .AddInterceptors(interceptors).Options);
    }

    /// <summary>Fails every save that would store a chargeback event, i.e. the chargeback's state save.</summary>
    private sealed class FailChargebackSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<OutboxEvent>().Any(e => e.State == EntityState.Added
                && e.Entity.DedupKey.StartsWith("ChargebackReceived", StringComparison.Ordinal))
                ? throw new DbUpdateException("chargeback save failed")
                : ValueTask.FromResult(result);
    }

    private static string FirstPaymentFailedPayload(long paymentId) =>
        $$"""{"Payment":{"Id":{{paymentId}},"OwnerId":"u1","MolliePaymentId":"tr_first","Status":"failed","Amount":10,"Currency":"EUR"},"OwnerId":"u1"}""";

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private WebhookService<string> Webhook(CashierDbContext<string> db) =>
        new(db, _mollie, _events, Options.Create(_options), NullLogger<WebhookService<string>>.Instance, _clock);

    private OutboxService<string> Outbox(CashierDbContext<string> db) =>
        new(db, _events, Options.Create(_options), NullLogger<OutboxService<string>>.Instance, _clock);

    private async Task OnPostgres(Func<Task> scenario)
    {
        await using var pg = await PostgresTestServer.CreateAsync<string>();
        _newContext = pg.NewContext;
        await scenario();
    }

    private async Task<(long SubscriptionId, long PaymentId)> SeedFirstPaymentAsync()
    {
        await using var db = _newContext();
        var subscription = new Subscription<string>
        {
            OwnerId = "u1", Name = "default", Plan = "pro", Status = SubscriptionStatus.Pending,
        };
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();
        var payment = new Payment<string>
        {
            OwnerId = "u1", MolliePaymentId = "tr_first", Status = "open", Amount = 10m, Currency = "EUR",
            SubscriptionId = subscription.Id,
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();

        var response = Substitute.For<PaymentResponse>();
        response.Id = "tr_first";
        response.Status = "paid";
        _mollie.GetPaymentAsync("tr_first", Arg.Any<CancellationToken>()).Returns(response);
        return (subscription.Id, payment.Id);
    }

    private async Task<List<OutboxEvent>> RowsAsync()
    {
        await using var db = _newContext();
        return await db.OutboxEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
    }

    // --- A handler that throws ---------------------------------------------------------------

    [Fact]
    public Task AThrowingHandlerLosesNoEvent_InMemory() => AThrowingHandlerLosesNoEvent();

    [RequiresPostgresFact]
    public Task AThrowingHandlerLosesNoEvent_Postgres() => OnPostgres(AThrowingHandlerLosesNoEvent);

    private async Task AThrowingHandlerLosesNoEvent()
    {
        var (subscriptionId, _) = await SeedFirstPaymentAsync();
        int calls = 0;
        _events.DispatchAsync(Arg.Any<SubscriptionCreated<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => ++calls == 1 ? Task.FromException(new InvalidOperationException("handler down")) : Task.CompletedTask);

        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first"); // does not throw

        // The events after the failed one went out in the same call.
        await _events.Received(1).DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        var failed = Assert.Single(await RowsAsync(), r => r.DispatchedAt == null);
        Assert.Equal("SubscriptionCreated:" + subscriptionId, failed.DedupKey);
        Assert.Equal(1, failed.Attempts);
        Assert.Contains("handler down", failed.LastError);

        // Not before its wait is over.
        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).ProcessAsync());

        _clock.Now += TimeSpan.FromMinutes(2);
        await using (var db = _newContext())
            Assert.Equal(1, await Outbox(db).ProcessAsync());

        // Both dispatches carry the event as it was: the activated subscription.
        await _events.Received(2).DispatchAsync(
            Arg.Is<SubscriptionCreated<string>>(e => e.Subscription.Id == subscriptionId && e.OwnerId == "u1"
                && e.Subscription.Status == SubscriptionStatus.Active),
            Arg.Any<CancellationToken>());
        Assert.Equal(2, calls);
        Assert.All(await RowsAsync(), r => Assert.NotNull(r.DispatchedAt));

        // Dispatched means done: a later pass sends nothing.
        _clock.Now += TimeSpan.FromHours(2);
        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).ProcessAsync());
        Assert.Equal(2, calls);
    }

    // --- The same event twice ----------------------------------------------------------------

    [Fact]
    public Task AnEventAlreadyInTheOutboxIsNotDispatchedAgain_InMemory() => AnEventAlreadyInTheOutbox();

    [RequiresPostgresFact]
    public Task AnEventAlreadyInTheOutboxIsNotDispatchedAgain_Postgres() => OnPostgres(AnEventAlreadyInTheOutbox);

    private async Task AnEventAlreadyInTheOutbox()
    {
        var (_, paymentId) = await SeedFirstPaymentAsync();
        await using (var db = _newContext())
        {
            // Recorded by another webhook call for the same payment that got there first.
            db.OutboxEvents.Add(new OutboxEvent
            {
                EventType = typeof(OrderPaymentPaid<>).FullName!, Payload = "{}",
                DedupKey = "OrderPaymentPaid:" + paymentId, DispatchedAt = _clock.Now,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first");

        await _events.DidNotReceive().DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        Assert.Single(await RowsAsync(), r => r.DedupKey == "OrderPaymentPaid:" + paymentId);
    }

    [RequiresPostgresFact]
    public Task TheTableRefusesASecondRowWithTheSameKey_Postgres() => OnPostgres(async () =>
    {
        await using var db = _newContext();
        db.OutboxEvents.Add(new OutboxEvent { EventType = "t", Payload = "{}", DedupKey = "k" });
        db.OutboxEvents.Add(new OutboxEvent { EventType = "t", Payload = "{}", DedupKey = "k" });
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    });

    [Fact]
    public Task TwoInstancesDispatchAFailedEventOnce_InMemory() => TwoInstances();

    [RequiresPostgresFact]
    public Task TwoInstancesDispatchAFailedEventOnce_Postgres() => OnPostgres(TwoInstances);

    private async Task TwoInstances()
    {
        var (_, paymentId) = await SeedFirstPaymentAsync();
        await using (var db = _newContext())
        {
            db.OutboxEvents.Add(new OutboxEvent
            {
                EventType = typeof(FirstPaymentFailed<>).FullName!,
                Payload = FirstPaymentFailedPayload(paymentId),
                DedupKey = "FirstPaymentFailed:" + paymentId, Attempts = 1,
            });
            await db.SaveChangesAsync();
        }

        // Instance B runs its pass while A is still inside the handler.
        int second = -1;
        _events.DispatchAsync(Arg.Any<FirstPaymentFailed<string>>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (second >= 0)
                    return;
                second = 0;
                await using var dbB = _newContext();
                second = await Outbox(dbB).ProcessAsync();
            });

        await using (var dbA = _newContext())
            Assert.Equal(1, await Outbox(dbA).ProcessAsync());

        Assert.Equal(0, second);
        await _events.Received(1).DispatchAsync(
            Arg.Is<FirstPaymentFailed<string>>(e => e.Payment.Id == paymentId && e.Payment.Status == "failed"),
            Arg.Any<CancellationToken>());
    }

    // --- Giving up, and the switch -------------------------------------------------------------

    [Fact]
    public async Task AnEventIsGivenUpAfterMaxAttempts()
    {
        _options.Outbox.MaxAttempts = 2;
        await SeedFirstPaymentAsync();
        _events.DispatchAsync(Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("always")));

        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first");
        _clock.Now += TimeSpan.FromMinutes(2);
        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).ProcessAsync());
        _clock.Now += TimeSpan.FromDays(1);
        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).ProcessAsync());

        await _events.Received(2).DispatchAsync(Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        var row = Assert.Single(await RowsAsync(), r => r.DispatchedAt == null);
        Assert.Equal(2, row.Attempts);
    }

    [Fact]
    public async Task AnUnknownEventTypeIsGivenUpWithoutDispatch()
    {
        await using (var db = _newContext())
        {
            db.OutboxEvents.Add(new OutboxEvent { EventType = "System.String", Payload = "\"x\"", DedupKey = "x" });
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).ProcessAsync());

        Assert.Empty(_events.ReceivedCalls());
        var row = Assert.Single(await RowsAsync());
        Assert.Equal(_options.Outbox.MaxAttempts, row.Attempts);
        Assert.Contains("Unknown event type", row.LastError);
    }

    [Fact]
    public async Task WithTheOutboxOffAThrowingHandlerEndsTheCallAsBefore()
    {
        _options.Outbox.Enabled = false;
        await SeedFirstPaymentAsync();
        _events.DispatchAsync(Arg.Any<SubscriptionCreated<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("handler down")));

        await using (var db = _newContext())
            await Assert.ThrowsAsync<InvalidOperationException>(() => Webhook(db).HandlePaymentAsync("tr_first"));

        await _events.DidNotReceive().DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        Assert.Empty(await RowsAsync());
    }

    // --- Review findings ----------------------------------------------------------------------

    [Fact]
    public async Task AFailureLaterInTheCallKeepsTheEventsWhoseStateWasSaved()
    {
        var (subscriptionId, _) = await SeedFirstPaymentAsync();
        var response = await _mollie.GetPaymentAsync("tr_first");
        response.AmountChargedBack = new Mollie.Api.Models.Amount(Mollie.Api.Models.Currency.EUR, 5.00m);

        await using (var db = _shared.NewContext(new FailChargebackSave()))
            await Assert.ThrowsAsync<DbUpdateException>(() => Webhook(db).HandlePaymentAsync("tr_first"));

        // The status change and the activation were saved, with their events: all three are kept,
        // due now. The chargeback's save failed, so its event is not.
        var rows = await RowsAsync();
        Assert.Equal(["FirstPaymentPaid", "OrderPaymentPaid", "SubscriptionCreated"],
            rows.Select(r => r.DedupKey.Split(':')[0]).Order(StringComparer.Ordinal));
        Assert.All(rows, r => Assert.Null(r.LockedUntil));
        Assert.All(rows, r => Assert.Null(r.DispatchedAt));
        await using (var db = _newContext())
            Assert.Equal(0m, (await db.Payments.SingleAsync()).AmountChargedBack);

        await using (var db = _newContext())
            Assert.Equal(3, await Outbox(db).ProcessAsync());
        await _events.Received(1).DispatchAsync(
            Arg.Is<SubscriptionCreated<string>>(e => e.Subscription.Id == subscriptionId), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheStoredEventReportsTheStateTheLiveDispatchReported()
    {
        // The status events are stored with the status save, before the subscription is registered
        // at Mollie; the row is refreshed before dispatch, so a redelivery reports the same state.
        var (subscriptionId, paymentId) = await SeedFirstPaymentAsync();

        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first");

        var row = Assert.Single(await RowsAsync(), r => r.DedupKey == "OrderPaymentPaid:" + paymentId);
        using var stored = System.Text.Json.JsonDocument.Parse(row.Payload);
        var storedSubscription = stored.RootElement.GetProperty("Subscription");
        var storedPayment = stored.RootElement.GetProperty("Payment");
        await using var verify = _newContext();
        var subscription = await verify.Subscriptions.SingleAsync(s => s.Id == subscriptionId);
        var payment = await verify.Payments.SingleAsync(p => p.Id == paymentId);
        Assert.Equal("active", storedSubscription.GetProperty("Status").GetString());
        // Saved after the event was first stored: only a refreshed row carries these.
        Assert.Equal(subscription.RowVersion, storedSubscription.GetProperty("RowVersion").GetUInt32());
        Assert.Equal(payment.UpdatedAt, storedPayment.GetProperty("UpdatedAt").GetDateTimeOffset());
    }

    /// <summary>
    /// The chargeback's save in its own transaction, failing once around the commit: before it (the
    /// database keeps nothing) or after it (the database keeps everything, the caller sees an error,
    /// and EF still tracks the rows as unsaved). The second case is an ambiguous commit.
    /// </summary>
    private sealed class ChargebackCommitFails(bool afterCommit) : DbTransactionInterceptor
    {
        private bool _failed;

        private bool Due(DbContext? context) => !_failed && context!.ChangeTracker.Entries<OutboxEvent>()
            .Any(e => e.State == EntityState.Added
                && e.Entity.DedupKey.StartsWith("ChargebackReceived", StringComparison.Ordinal));

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!afterCommit && Due(eventData.Context))
            {
                _failed = true;
                throw new DbUpdateException("commit refused");
            }

            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (afterCommit && Due(eventData.Context))
            {
                _failed = true;
                throw new DbUpdateException("connection lost after the commit");
            }

            return Task.CompletedTask;
        }
    }

    [RequiresPostgresFact]
    public Task AFailureAfterTheCommitDeliversTheChargebackOnce_Postgres() => ChargebackCommitFailure(afterCommit: true);

    /// <summary>The known-negative: a commit refused stores nothing, and the repeat reports the chargeback.</summary>
    [RequiresPostgresFact]
    public Task AFailureBeforeTheCommitDeliversTheChargebackOnce_Postgres() => ChargebackCommitFailure(afterCommit: false);

    private async Task ChargebackCommitFailure(bool afterCommit)
    {
        await using var pg = await PostgresTestServer.CreateAsync<string>();
        _newContext = pg.NewContext;
        {
            // The chargeback's state and its event row go into the database in one commit, or neither
            // does. After a commit the caller could not confirm, the call drops the row it still
            // tracks as unsaved; the stored row is not touched, and the outbox delivers it once its
            // lease runs out. Mollie's repeat of the webhook finds the amount stored and adds nothing.
            await SeedFirstPaymentAsync();
            var response = await _mollie.GetPaymentAsync("tr_first");
            response.AmountChargedBack = new Mollie.Api.Models.Amount(Mollie.Api.Models.Currency.EUR, 5.00m);

            await using (var db = pg.NewContext([new ChargebackCommitFails(afterCommit)]))
            {
                db.Database.AutoTransactionBehavior = AutoTransactionBehavior.Always;
                await Assert.ThrowsAsync<DbUpdateException>(() => Webhook(db).HandlePaymentAsync("tr_first"));
            }

            await using (var db = _newContext())
                Assert.Equal(afterCommit ? 5m : 0m, (await db.Payments.SingleAsync()).AmountChargedBack);
            Assert.Equal(afterCommit ? 1 : 0, (await RowsAsync()).Count(r => r.DedupKey.StartsWith("ChargebackReceived", StringComparison.Ordinal)));

            await using (var db = _newContext())
                Assert.Equal(3, await Outbox(db).ProcessAsync()); // the call's other events are due now
            await _events.DidNotReceive().DispatchAsync(Arg.Any<ChargebackReceived<string>>(), Arg.Any<CancellationToken>());

            _clock.Now += TimeSpan.FromHours(1); // past the 5-minute lease
            await using (var db = _newContext())
            {
                await Webhook(db).HandlePaymentAsync("tr_first");
                await Outbox(db).ProcessAsync();
            }

            // After the commit the outbox delivers the stored row; before it nothing was stored, so the
            // repeat sees the chargeback as new and reports it itself. Either way exactly once.
            await _events.Received(1).DispatchAsync(Arg.Any<ChargebackReceived<string>>(), Arg.Any<CancellationToken>());
            await _events.Received(1).DispatchAsync(
                Arg.Is<ChargebackReceived<string>>(e => e.Amount == 5m), Arg.Any<CancellationToken>());
        }
    }

    /// <summary>Lets the first save through and fails every later one: the process "stops" after it.</summary>
    private sealed class StopAfterFirstSave : SaveChangesInterceptor
    {
        private int _saves;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ++_saves > 1 ? throw new DbUpdateException("process stopped") : ValueTask.FromResult(result);
    }

    [Fact]
    public async Task AStopRightAfterTheStatusSave_LosesNoPaymentEvent()
    {
        // Mollie's repeat of the webhook finds the status stored and records nothing, so the events
        // of the status change must be stored in that same save. Before 2026-12-13 they were stored
        // in a later one, and a stop between the two lost OrderPaymentPaid and FirstPaymentPaid.
        var (subscriptionId, paymentId) = await SeedFirstPaymentAsync();

        await using (var db = _shared.NewContext(new StopAfterFirstSave()))
            await Assert.ThrowsAnyAsync<Exception>(() => Webhook(db).HandlePaymentAsync("tr_first"));

        // Mollie retries: nothing new.
        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first");
        await _events.DidNotReceive().DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());

        // The outbox delivers them once the stopped call's lease runs out.
        _clock.Now += TimeSpan.FromHours(1); // past the 5-minute lease
        await using (var db = _newContext())
            Assert.Equal(3, await Outbox(db).ProcessAsync());
        await _events.Received(1).DispatchAsync(
            Arg.Is<OrderPaymentPaid<string>>(e => e.Payment.Id == paymentId), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(
            Arg.Is<FirstPaymentPaid<string>>(e => e.Payment.Id == paymentId), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(
            Arg.Is<SubscriptionCreated<string>>(e => e.Subscription.Id == subscriptionId), Arg.Any<CancellationToken>());
        await using (var db = _newContext())
            Assert.Equal(SubscriptionStatus.Active, (await db.Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task WhatAFailedHandlerLeftUnsavedIsNotCommitted()
    {
        var (_, paymentId) = await SeedFirstPaymentAsync();
        _events.DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<OrderPaymentPaid<string>>().Payment.Status = "changed by a failed handler";
                return Task.FromException(new InvalidOperationException("handler down"));
            });

        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first");

        await _events.Received(1).DispatchAsync(Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        await using (var db = _newContext())
            Assert.Equal("paid", (await db.Payments.SingleAsync()).Status);
        var rows = await RowsAsync();
        Assert.Equal(1, Assert.Single(rows, r => r.DedupKey == "OrderPaymentPaid:" + paymentId).Attempts);
        Assert.Equal(2, rows.Count(r => r.DispatchedAt != null));
    }

    [Fact]
    public async Task EventsThatWaitDoNotHideADueOneBehindThem()
    {
        var (_, paymentId) = await SeedFirstPaymentAsync();
        await using (var db = _newContext())
        {
            for (int i = 0; i < 150; i++)
            {
                db.OutboxEvents.Add(new OutboxEvent
                {
                    EventType = "waiting", Payload = "{}", DedupKey = "waiting:" + i, LockedUntil = _clock.Now.AddHours(1),
                });
            }

            db.OutboxEvents.Add(new OutboxEvent
            {
                EventType = typeof(FirstPaymentFailed<>).FullName!, Payload = FirstPaymentFailedPayload(paymentId),
                DedupKey = "FirstPaymentFailed:" + paymentId,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(1, await Outbox(db).ProcessAsync());
    }

    // --- Retention ---------------------------------------------------------------------------

    private OutboxEvent Row(string key, int? dispatchedDaysAgo, int attempts = 0) => new()
    {
        EventType = "t", Payload = "{}", DedupKey = key, Attempts = attempts,
        DispatchedAt = dispatchedDaysAgo is { } d ? _clock.Now.AddDays(-d) : null,
        CreatedAt = _clock.Now.AddDays(-(dispatchedDaysAgo ?? 0)),
    };

    [Fact]
    public Task OnlyEventsDispatchedLongerAgoThanRetentionAreDeleted_InMemory() => OnlyExpiredAreDeleted();

    [RequiresPostgresFact]
    public Task OnlyEventsDispatchedLongerAgoThanRetentionAreDeleted_Postgres() => OnPostgres(OnlyExpiredAreDeleted);

    private async Task OnlyExpiredAreDeleted()
    {
        await using (var db = _newContext())
        {
            db.OutboxEvents.AddRange(
                Row("old", 31), Row("recent", 29), Row("waiting", null),
                Row("given-up", null, _options.Outbox.MaxAttempts));
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(1, await Outbox(db).PurgeAsync());
        Assert.Equal(["recent", "waiting", "given-up"], (await RowsAsync()).Select(r => r.DedupKey));

        _options.Outbox.RetentionDays = 10;
        await using (var db = _newContext())
            Assert.Equal(1, await Outbox(db).PurgeAsync());
        Assert.Equal(["waiting", "given-up"], (await RowsAsync()).Select(r => r.DedupKey));
    }

    [Fact]
    public async Task ExpiredEventsBeyondOnePageAreAllDeleted()
    {
        await using (var db = _newContext())
        {
            for (int i = 0; i < 1200; i++)
                db.OutboxEvents.Add(Row("old:" + i, 40));
            db.OutboxEvents.Add(Row("waiting", null));
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(1200, await Outbox(db).PurgeAsync());
        Assert.Equal("waiting", Assert.Single(await RowsAsync()).DedupKey);
    }

    // Rows are scanned by Id; a full page that ends in a row created after the cut-off stops the
    // scan. An expired row dispatched late, behind 500 recent ones, waits for a later pass.
    [Fact]
    public async Task TheScanStopsAtRowsCreatedAfterTheCutoff()
    {
        await using (var db = _newContext())
        {
            for (int i = 0; i < 500; i++)
                db.OutboxEvents.Add(Row("recent:" + i, 1));
            db.OutboxEvents.Add(Row("old-behind", 40));
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).PurgeAsync());
        Assert.Equal(501, (await RowsAsync()).Count);
    }

    // Relational only: the page is one transaction, so a conflict rolls back its other deletes.
    // InMemory reports no conflict for a row already gone, so it cannot show this.
    [RequiresPostgresFact]
    public Task ARowChangedByAnotherInstanceDoesNotStopThePurge_Postgres() => OnPostgres(async () =>
    {
        await using (var db = _newContext())
        {
            for (int i = 0; i < 700; i++)
                db.OutboxEvents.Add(Row("old:" + i, 40));
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
        {
            // Tracked here, then changed by "another instance": its RowVersion no longer matches.
            var first = await db.OutboxEvents.OrderBy(e => e.Id).FirstAsync();
            await using (var other = _newContext())
            {
                (await other.OutboxEvents.SingleAsync(e => e.Id == first.Id)).LastError = "touched";
                await other.SaveChangesAsync();
            }

            Assert.Equal(200, await Outbox(db).PurgeAsync());
            Assert.DoesNotContain(db.ChangeTracker.Entries<OutboxEvent>(), e => e.State == EntityState.Deleted);
        }

        Assert.Equal(500, (await RowsAsync()).Count);
    });

    [Theory]
    [InlineData(0)]
    [InlineData(36501)]
    public async Task ARetentionOutOfRangeIsRefused(int days)
    {
        _options.Outbox.RetentionDays = days;
        await using var db = _newContext();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Outbox(db).PurgeAsync());
    }

    [Fact]
    public async Task WithoutRetentionNothingIsDeleted()
    {
        _options.Outbox.RetentionDays = null;
        await using (var db = _newContext())
        {
            db.OutboxEvents.Add(Row("old", 400));
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).PurgeAsync());
        Assert.Single(await RowsAsync());
    }

    // Measured: this name does not resolve, so the prefix check alone already refuses it. The
    // exact-name check in Deserialize is defence in depth and is not pinned by this test.
    [Fact]
    public async Task ATypeNameThatOnlyStartsLikeAnEventIsGivenUp()
    {
        var (_, paymentId) = await SeedFirstPaymentAsync();
        await using (var db = _newContext())
        {
            db.OutboxEvents.Add(new OutboxEvent
            {
                EventType = "CashierMollie.Events.FirstPaymentFailed`1[[System.Int32, System.Private.CoreLib]]",
                Payload = FirstPaymentFailedPayload(paymentId), DedupKey = "x",
            });
            await db.SaveChangesAsync();
        }

        await using (var db = _newContext())
            Assert.Equal(0, await Outbox(db).ProcessAsync());

        Assert.Empty(_events.ReceivedCalls());
        Assert.Equal(_options.Outbox.MaxAttempts, Assert.Single(await RowsAsync()).Attempts);
    }

    [RequiresPostgresFact]
    public Task WithoutTheTableTheWebhookDispatchesDirectly_Postgres() => OnPostgres(async () =>
    {
        await SeedFirstPaymentAsync();
        await using (var db = _newContext())
            await db.Database.ExecuteSqlRawAsync("DROP TABLE cashier_outbox_events");

        await using (var db = _newContext())
            await Webhook(db).HandlePaymentAsync("tr_first");

        await _events.Received(1).DispatchAsync(Arg.Any<SubscriptionCreated<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
        await using (var db = _newContext())
            Assert.Equal("paid", (await db.Payments.SingleAsync()).Status);
    });
}
