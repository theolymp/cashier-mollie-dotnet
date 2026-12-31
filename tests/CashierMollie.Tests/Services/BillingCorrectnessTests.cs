using System.Text.Json;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mollie.Api.Models;
using Mollie.Api.Models.Payment.Response;
using Mollie.Api.Models.Refund.Response;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CashierMollie.Tests.Services;

/// <summary>
/// Refunds made outside the library, a first payment paid after the cancellation, and
/// subscriptions Mollie stops by itself. Mollie is mocked throughout.
/// </summary>
public sealed class BillingCorrectnessTests : IDisposable
{
    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly CashierDbContext<string> _db;
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>().WithRecurringDefaults();
    private readonly ICashierEventDispatcher _events = Substitute.For<ICashierEventDispatcher>();
    private readonly CashierMollieOptions _options = new()
    {
        WebhookUrl = "https://example.test/cashier/webhook",
        Interval = BillingInterval.Days,
        CycleDays = 30,
        SubscriptionSync = { Enabled = true },
    };
    private readonly WebhookService<string> _webhook;
    private readonly RefundService<string> _refunds;
    private readonly MollieBillingEngine<string> _engine;
    private readonly SubscriptionSyncService<string> _sync;

    public BillingCorrectnessTests()
    {
        _db = TestDbContextFactory.Create(_dbName);
        var options = Options.Create(_options);
        _webhook = new WebhookService<string>(_db, _mollie, _events, options, NullLogger<WebhookService<string>>.Instance);
        _refunds = new RefundService<string>(_db, _mollie, _events, options, NullLogger<RefundService<string>>.Instance);
        _engine = new MollieBillingEngine<string>(_db, _mollie, _events, options,
            new CouponService<string>(_db, Substitute.For<ICouponRepository>(), _events),
            new FakePlanPriceResolver<string>().With("pro", 9.99m), _refunds,
            NullLogger<MollieBillingEngine<string>>.Instance);
        _sync = new SubscriptionSyncService<string>(_db, _mollie, _events, options,
            NullLogger<SubscriptionSyncService<string>>.Instance);
    }

    public void Dispose() => _db.Dispose();

    // ── Refunds made outside the library ──

    [Fact]
    public async Task DashboardRefund_IsReportedOncePerAmount()
    {
        var payment = await PaidPayment();

        Mollie("paid", refunded: 3m);
        await _webhook.HandlePaymentAsync("tr_1");
        await _webhook.HandlePaymentAsync("tr_1");
        Mollie("paid", refunded: 10m);
        await _webhook.HandlePaymentAsync("tr_1");

        Assert.Equal([3m, 7m], ExternalRefunds());
        Assert.Equal(10m, payment.AmountRefunded);
    }

    [Fact]
    public async Task DashboardRefund_LeavesPaidAtAlone()
    {
        var payment = await PaidPayment();
        var paidAt = payment.PaidAt;

        Mollie("paid", refunded: 3m);
        await _webhook.HandlePaymentAsync("tr_1");

        Assert.Equal(paidAt, payment.PaidAt);
    }

    [Fact]
    public async Task OwnRefund_IsNotReported_EvenWhenTheWebhookArrivesDuringTheCall()
    {
        var payment = await PaidPayment();
        Mollie("paid", refunded: 4m);
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                // Mollie lists the refund it counts in the total, with the metadata it was sent.
                var made = Refund("re_1");
                made.Metadata = JsonSerializer.Serialize(call.ArgAt<IReadOnlyDictionary<string, string>>(4));
                _mollie.ListRefundsAsync("tr_1", Arg.Any<CancellationToken>())
                    .Returns(new List<RefundResponse> { made });
                await _webhook.HandlePaymentAsync("tr_1");
                return made;
            });

        await _refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m);
        await _webhook.HandlePaymentAsync("tr_1");

        Assert.Empty(ExternalRefunds());
        Assert.Equal(4m, payment.AmountRefunded);
    }

    [Fact]
    public async Task RefusedRefund_LeavesNothingBooked()
    {
        var payment = await PaidPayment();
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new FakeMollieException("refused", 422));

        await Assert.ThrowsAsync<FakeMollieException>(() => _refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m));

        Assert.Equal(0m, (await Stored(payment.Id)).AmountRefunded);
    }

    [Theory]
    [InlineData(0, 4)] // Mollie shows no refund yet: it may still be under way
    [InlineData(4, 4)] // Mollie shows it: it stays booked
    public async Task RefundWithUnknownOutcome_IsSettledByWhatMollieShows(int atMollie, int booked)
    {
        var payment = await PaidPayment();
        Mollie("paid", refunded: atMollie);
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection lost"));

        await Assert.ThrowsAsync<RefundPendingException>(() => _refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m));

        Assert.Equal(booked, (await Stored(payment.Id)).AmountRefunded);
    }

    // ── A first payment paid after the cancellation ──

    [Theory]
    [InlineData(0)]
    [InlineData(14)]
    public async Task FirstPaymentPaidAfterCancel_StartsNothing_AndSaysSo(int trialDays)
    {
        var (subscription, _) = await PendingSubscription(trialDays);
        await _engine.CancelSubscriptionAsync(subscription, immediately: false);

        Assert.True(subscription.IsEnded());
        Assert.False(subscription.OnTrial());
        await Assert.ThrowsAsync<CashierException>(() => _engine.ResumeSubscriptionAsync(subscription));

        Mollie("paid");
        await _webhook.HandlePaymentAsync("tr_1");
        await _webhook.HandlePaymentAsync("tr_1");

        await _events.Received(1).DispatchAsync(
            Arg.Any<FirstPaymentPaidAfterCancellation<string>>(), Arg.Any<CancellationToken>());
        await _events.DidNotReceive().DispatchAsync(Arg.Any<SubscriptionCreated<string>>(), Arg.Any<CancellationToken>());
        await _mollie.DidNotReceiveWithAnyArgs().CreateSubscriptionAsync(default!, default, default!, default!,
            default!, default!, default, default, default);
        Assert.Equal(SubscriptionStatus.Cancelled, subscription.Status);
    }

    [Fact]
    public async Task FirstPaymentPaidWhilePending_IsNotReportedAsCancelled()
    {
        await PendingSubscription(trialDays: 0);

        Mollie("paid");
        await _webhook.HandlePaymentAsync("tr_1");

        await _events.DidNotReceive().DispatchAsync(
            Arg.Any<FirstPaymentPaidAfterCancellation<string>>(), Arg.Any<CancellationToken>());
    }

    // ── Subscriptions Mollie stops by itself ──

    [Theory]
    [InlineData("canceled")]
    [InlineData("completed")]
    public async Task StoppedAtMollie_EndsWithThePaidCycle(string mollieStatus)
    {
        var subscription = await RegisteredSubscription();
        AtMollie(mollieStatus);

        Assert.Equal(1, await _sync.ProcessAsync());
        Assert.Equal(0, await _sync.ProcessAsync());

        Assert.Equal(SubscriptionStatus.Cancelled, subscription.Status);
        Assert.Equal(subscription.CycleStartedAt!.Value.AddDays(30).Date, subscription.EndsAt!.Value.Date);
        await _events.Received(1).DispatchAsync(
            Arg.Is<SubscriptionStoppedAtMollie<string>>(e => e.MollieStatus == mollieStatus), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(Arg.Any<SubscriptionCancelled<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SuspendedAtMollie_PausesUntilMollieReportsActiveAgain()
    {
        var subscription = await RegisteredSubscription();

        AtMollie("suspended");
        await _sync.ProcessAsync();
        await _sync.ProcessAsync();
        Assert.Equal(SubscriptionStatus.Paused, subscription.Status);
        Assert.False(DunningPolicy.HasAccess(subscription, _options.Dunning, DateTimeOffset.UtcNow));

        AtMollie("active");
        await _sync.ProcessAsync();
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);

        await _events.Received(1).DispatchAsync(
            Arg.Any<SubscriptionStoppedAtMollie<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(Arg.Any<SubscriptionResumed<string>>(), Arg.Any<CancellationToken>());
        await _mollie.DidNotReceiveWithAnyArgs().CancelSubscriptionAsync(default!, default!, default);
    }

    [Fact]
    public async Task PausedSubscription_CanBeCancelled_AndEndsAtOnce()
    {
        var subscription = await RegisteredSubscription();
        AtMollie("suspended");
        await _sync.ProcessAsync();

        await _engine.CancelSubscriptionAsync(subscription, immediately: false);

        Assert.Equal(SubscriptionStatus.Cancelled, subscription.Status);
        Assert.True(subscription.IsEnded());
    }

    [Theory]
    [InlineData("active")]
    [InlineData("pending")]
    [InlineData("something-new")]
    public async Task OtherStatus_ChangesNothing(string mollieStatus)
    {
        var subscription = await RegisteredSubscription();
        AtMollie(mollieStatus);

        Assert.Equal(0, await _sync.ProcessAsync());
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
        Assert.Null(subscription.EndsAt);
    }

    [Fact]
    public async Task FailedLookup_ChangesNothing()
    {
        var subscription = await RegisteredSubscription();
        _mollie.GetSubscriptionAsync("cst_1", "sub_1", Arg.Any<CancellationToken>())
            .ThrowsAsync(new FakeMollieException("not found", 404));

        Assert.Equal(0, await _sync.ProcessAsync());
        Assert.Equal(SubscriptionStatus.Active, subscription.Status);
    }

    // ── Review of the above ──

    [Theory]
    [InlineData(0)]
    [InlineData(14)]
    public async Task PendingSubscription_CanBeCancelledThroughCashierService(int trialDays)
    {
        var (subscription, _) = await PendingSubscription(trialDays);
        var owner = new TestBillable("u1", "cst_1");

        await Service().CancelAsync(owner, subscription.Name);
        Mollie("paid");
        await _webhook.HandlePaymentAsync("tr_1");

        await _events.Received(1).DispatchAsync(
            Arg.Any<FirstPaymentPaidAfterCancellation<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResumedByTheSync_WithAFailedPayment_IsPastDue()
    {
        var subscription = await RegisteredSubscription();
        AtMollie("suspended");
        await _sync.ProcessAsync();
        _db.Payments.Add(new Payment<string>
        {
            OwnerId = "u1", MolliePaymentId = "tr_failed", Status = "failed", Amount = 11.89m, Currency = "EUR",
            AmountNet = 9.99m, Subscription = subscription, FailedAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync();

        AtMollie("active");
        await _sync.ProcessAsync();

        Assert.Equal(SubscriptionStatus.PastDue, subscription.Status);
        Assert.NotNull(subscription.PastDueSince);
        await _events.Received(1).DispatchAsync(Arg.Any<SubscriptionPastDue<string>>(), Arg.Any<CancellationToken>());
        await _events.DidNotReceive().DispatchAsync(Arg.Any<SubscriptionResumed<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedRefund_IsKept_WhileAnotherRefundIsInFlight()
    {
        var payment = await PaidPayment();
        Mollie("paid", refunded: 4m); // the second one reached Mollie, the first has not yet
        int calls = 0;
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                if (++calls > 1)
                    throw new HttpRequestException("connection lost");
                await Assert.ThrowsAsync<RefundPendingException>(() => _refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m));
                return Refund("re_1");
            });

        await _refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m);

        Assert.Equal(8m, (await Stored(payment.Id)).AmountRefunded);
    }

    [Fact]
    public async Task CancellationAfterMollieRefunded_StillRecordsTheRefund()
    {
        var payment = await PaidPayment();
        using var cts = new CancellationTokenSource();
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await cts.CancelAsync();
                return Refund("re_1");
            });

        await _refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m, ct: cts.Token);

        Assert.Equal(1, await _db.Refunds.CountAsync());
        await _events.Received(1).DispatchAsync(Arg.Any<RefundInitiated<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TakingARefundBack_IsRetriedOnAConflict()
    {
        var conflict = new ConflictOnce();
        using var db = new CashierDbContext<string>(new DbContextOptionsBuilder<CashierDbContext<string>>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).AddInterceptors(conflict).Options);
        var payment = new Payment<string>
        {
            OwnerId = "u1", MolliePaymentId = "tr_1", Status = "paid", Amount = 11.89m, Currency = "EUR",
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns<Task<RefundResponse>>(_ =>
            {
                conflict.Armed = true;
                throw new FakeMollieException("refused", 422);
            });
        var refunds = new RefundService<string>(db, _mollie, _events, Options.Create(_options),
            NullLogger<RefundService<string>>.Instance);

        await Assert.ThrowsAsync<FakeMollieException>(() => refunds.RefundAsync(payment, Guid.NewGuid().ToString(), 4m));

        Assert.Equal(0m, (await db.Payments.AsNoTracking().SingleAsync()).AmountRefunded);
    }

    [Theory]
    [InlineData(true, 2)] // the sync could not know the immediate end, so ours is sent too
    [InlineData(false, 1)]
    public async Task Cancel_SurvivesTheSyncSeeingTheCancellationFirst(bool immediately, int events)
    {
        string name = Guid.NewGuid().ToString();
        using var mine = TestDbContextFactory.Create(name);
        using var other = TestDbContextFactory.Create(name);
        var subscription = new Subscription<string>
        {
            OwnerId = "u1", Plan = "pro", MollieCustomerId = "cst_1", MollieSubscriptionId = "sub_1",
            Status = SubscriptionStatus.Active, PriceNet = 9.99m, TaxRatePercent = 19m,
            CycleStartedAt = DateTimeOffset.UtcNow.AddDays(-10),
        };
        mine.Subscriptions.Add(subscription);
        await mine.SaveChangesAsync();
        var options = Options.Create(_options);
        var sync = new SubscriptionSyncService<string>(other, _mollie, _events, options,
            NullLogger<SubscriptionSyncService<string>>.Instance);
        var engine = new MollieBillingEngine<string>(mine, _mollie, _events, options,
            new CouponService<string>(mine, Substitute.For<ICouponRepository>(), _events),
            new FakePlanPriceResolver<string>().With("pro", 9.99m), _refunds,
            NullLogger<MollieBillingEngine<string>>.Instance);
        _mollie.CancelSubscriptionAsync("cst_1", "sub_1", Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            AtMollie("canceled");
            Assert.Equal(1, await sync.ProcessAsync());
        });

        await engine.CancelSubscriptionAsync(subscription, immediately);

        var stored = await other.Subscriptions.AsNoTracking().SingleAsync();
        Assert.Equal(immediately, stored.IsEnded());
        Assert.Equal(SubscriptionStatus.Cancelled, stored.Status);
        await _events.Received(events).DispatchAsync(Arg.Any<SubscriptionCancelled<string>>(),
            Arg.Any<CancellationToken>());
    }

    private sealed class ConflictOnce : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        public bool Armed { get; set; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            Armed = false;
            throw new DbUpdateConcurrencyException("changed meanwhile");
        }
    }

    private CashierService<string> Service() =>
        new(_db, _engine, _mollie, _events, Options.Create(_options), NullLogger<CashierService<string>>.Instance);

    // ── Setup ──

    private void Mollie(string status, decimal? refunded = null)
    {
        var p = Substitute.For<PaymentResponse>();
        p.Id = "tr_1";
        p.Status = status;
        p.Amount = new Amount(Currency.EUR, 11.89m);
        if (refunded.HasValue)
            p.AmountRefunded = new Amount(Currency.EUR, refunded.Value);
        _mollie.GetPaymentAsync("tr_1", Arg.Any<CancellationToken>()).Returns(p);
    }

    private void AtMollie(string status)
    {
        var s = Substitute.For<global::Mollie.Api.Models.Subscription.Response.SubscriptionResponse>();
        s.Id = "sub_1";
        s.Status = status;
        _mollie.GetSubscriptionAsync("cst_1", "sub_1", Arg.Any<CancellationToken>()).Returns(s);
    }

    private static RefundResponse Refund(string id)
    {
        var response = Substitute.For<RefundResponse>();
        response.Id = id;
        response.Status = "pending";
        return response;
    }

    private IEnumerable<decimal> ExternalRefunds() => _events.ReceivedCalls()
        .Select(c => c.GetArguments()[0]).OfType<ExternalRefundReceived<string>>().Select(e => e.Amount);

    private Task<Payment<string>> Stored(long id) => _db.Payments.AsNoTracking().SingleAsync(p => p.Id == id);

    private async Task<Payment<string>> PaidPayment()
    {
        var payment = new Payment<string>
        {
            OwnerId = "u1", MolliePaymentId = "tr_1", Status = "paid", Amount = 11.89m, Currency = "EUR",
            PaidAt = DateTimeOffset.UtcNow.AddDays(-3),
        };
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync();
        return payment;
    }

    private async Task<(Subscription<string>, Payment<string>)> PendingSubscription(int trialDays)
    {
        var subscription = new Subscription<string>
        {
            OwnerId = "u1", Plan = "pro", MollieCustomerId = "cst_1", Status = SubscriptionStatus.Pending,
            PriceNet = 9.99m, TaxRatePercent = 19m,
            TrialEndsAt = trialDays > 0 ? DateTimeOffset.UtcNow.AddDays(trialDays) : null,
        };
        var payment = new Payment<string>
        {
            OwnerId = "u1", MolliePaymentId = "tr_1", Status = "open", Amount = 11.89m, Currency = "EUR",
            AmountNet = 9.99m, Subscription = subscription,
        };
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync();
        return (subscription, payment);
    }

    private async Task<Subscription<string>> RegisteredSubscription()
    {
        var subscription = new Subscription<string>
        {
            OwnerId = "u1", Plan = "pro", MollieCustomerId = "cst_1", MollieSubscriptionId = "sub_1",
            Status = SubscriptionStatus.Active, PriceNet = 9.99m, TaxRatePercent = 19m,
            CycleStartedAt = DateTimeOffset.UtcNow.AddDays(-10),
        };
        _db.Subscriptions.Add(subscription);
        await _db.SaveChangesAsync();
        return subscription;
    }

    // ── Races and failures around an early end and a registration ──

    private MollieBillingEngine<string> Engine(CashierDbContext<string> db) =>
        new(db, _mollie, _events, Options.Create(_options),
            new CouponService<string>(db, Substitute.For<ICouponRepository>(), _events),
            new FakePlanPriceResolver<string>().With("pro", 9.99m),
            new RefundService<string>(db, _mollie, _events, Options.Create(_options),
                NullLogger<RefundService<string>>.Instance),
            NullLogger<MollieBillingEngine<string>>.Instance);

    private static async Task<Subscription<string>> PaidCycle(CashierDbContext<string> db, params decimal[] grossParts)
    {
        var subscription = new Subscription<string>
        {
            OwnerId = "u1", Plan = "pro", MollieCustomerId = "cst_1", MollieSubscriptionId = "sub_1",
            Status = SubscriptionStatus.Active, PriceNet = 9.99m, TaxRatePercent = 19m,
            CycleStartedAt = DateTimeOffset.UtcNow.AddDays(-10), CycleValueNet = 9.99m,
        };
        db.Subscriptions.Add(subscription);
        for (int i = 0; i < grossParts.Length; i++)
        {
            db.Payments.Add(new Payment<string>
            {
                OwnerId = "u1", Subscription = subscription, MolliePaymentId = $"tr_{i + 1}", Status = "paid",
                Amount = grossParts[i], Currency = "EUR", AmountNet = Math.Round(grossParts[i] / 1.19m, 2),
                TaxRatePercent = 19m, PaidAt = DateTimeOffset.UtcNow.AddDays(-10).AddMinutes(-i),
            });
        }
        await db.SaveChangesAsync();
        return subscription;
    }

    private void MollieRefunds()
    {
        int n = 0;
        _mollie.CreateRefundAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Refund($"re_{++n}")));
    }

    private int RefundCalls() => _mollie.ReceivedCalls()
        .Count(c => c.GetMethodInfo().Name == nameof(IMollieClientService.CreateRefundAsync));

    [Fact]
    public async Task EarlyEnd_RacingAnUpgrade_DoesNotRefundTheSameDaysAgain()
    {
        MollieRefunds();
        string name = Guid.NewGuid().ToString();
        using var mine = TestDbContextFactory.Create(name);
        using var other = TestDbContextFactory.Create(name);
        var subscription = await PaidCycle(mine, 11.89m);
        var theirs = await other.Subscriptions.SingleAsync();
        bool raced = false;
        _mollie.CancelSubscriptionAsync("cst_1", "sub_1", Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            if (raced)
                return;
            raced = true;
            await Engine(other).UpgradeAsync(new TestBillable("u1", "cst_1", "mdt_1"), "bigger", "max",
                [theirs], new UpgradeOptions { OffsetCredit = false });
        });

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(
            () => Engine(mine).CancelImmediatelyWithRefundAsync(subscription));

        Assert.Equal(1, RefundCalls());
    }

    [Fact]
    public async Task CancelDuringRegistration_LeavesNoSubscriptionAtMollie()
    {
        var (subscription, payment) = await PendingSubscription(trialDays: 0);
        subscription.Status = SubscriptionStatus.Active;
        subscription.CycleStartedAt = DateTimeOffset.UtcNow;
        payment.MollieMandateId = "mdt_1";
        await _db.SaveChangesAsync();
        Mollie("paid");
        CancelWhileRegistering(subscription.Id);

        await Record.ExceptionAsync(() => _webhook.HandlePaymentAsync("tr_1"));

        await _mollie.Received(1).CancelSubscriptionAsync("cst_1", "sub_late", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancelDuringRepriceRegistration_LeavesNoSubscriptionAtMollie()
    {
        var (subscription, payment) = await PendingSubscription(trialDays: 0);
        subscription.Status = SubscriptionStatus.Active;
        subscription.CycleStartedAt = DateTimeOffset.UtcNow;
        payment.Status = "paid";
        payment.MollieMandateId = "mdt_1";
        await _db.SaveChangesAsync();
        CancelWhileRegistering(subscription.Id);

        await Record.ExceptionAsync(() => _engine.RepriceAsync("u1"));

        await _mollie.Received(1).CancelSubscriptionAsync("cst_1", "sub_late", Arg.Any<CancellationToken>());
    }

    /// <summary>Mollie accepts the registration while another context ends the subscription.</summary>
    private void CancelWhileRegistering(long id)
    {
        var name = _dbName;
        _mollie.CreateSubscriptionAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<DateTimeOffset?>(),
                Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                using var other = TestDbContextFactory.Create(name);
                await Engine(other).CancelSubscriptionAsync(
                    await other.Subscriptions.SingleAsync(s => s.Id == id), immediately: true);
                var response = Substitute.For<global::Mollie.Api.Models.Subscription.Response.SubscriptionResponse>();
                response.Id = "sub_late";
                return response;
            });
    }

    [Fact]
    public async Task EarlyEnd_WithAFailingRefundHandler_DoesNotReportTheRefundAsOwed()
    {
        MollieRefunds();
        var subscription = await PaidCycle(_db, 11.89m);
        _events.DispatchAsync(Arg.Any<RefundInitiated<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("handler"));

        var result = await _engine.CancelImmediatelyWithRefundAsync(subscription);

        Assert.True(result.RefundedGross > 0m);
        Assert.Equal(0m, result.UnrefundedNet);
    }

    [Fact]
    public async Task EarlyEnd_WhenTheSecondRefundFails_ReportsTheFirstAsRefunded()
    {
        var subscription = await PaidCycle(_db, 5.95m, 5.95m);
        _mollie.CreateRefundAsync(Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(), Arg.Any<string?>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(Refund("re_1")),
                _ => Task.FromException<RefundResponse>(new FakeMollieException("refused", 422)));

        var result = await _engine.CancelImmediatelyWithRefundAsync(subscription);

        Assert.Equal(5.95m, result.RefundedGross);
        Assert.InRange(result.UnrefundedNet, 0.01m, result.ValueNet - 4.99m);
    }
}
