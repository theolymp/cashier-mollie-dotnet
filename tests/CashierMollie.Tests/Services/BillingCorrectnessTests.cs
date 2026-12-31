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
    private readonly CashierDbContext<string> _db = TestDbContextFactory.Create();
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
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                await _webhook.HandlePaymentAsync("tr_1");
                return Refund("re_1");
            });

        await _refunds.RefundAsync(payment, 4m);
        await _webhook.HandlePaymentAsync("tr_1");

        Assert.Empty(ExternalRefunds());
        Assert.Equal(4m, payment.AmountRefunded);
    }

    [Fact]
    public async Task RefusedRefund_LeavesNothingBooked()
    {
        var payment = await PaidPayment();
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new FakeMollieException("refused", 422));

        await Assert.ThrowsAsync<FakeMollieException>(() => _refunds.RefundAsync(payment, 4m));

        Assert.Equal(0m, (await Stored(payment.Id)).AmountRefunded);
    }

    [Theory]
    [InlineData(0, 0)] // Mollie shows no refund: it did not happen
    [InlineData(4, 4)] // Mollie shows it: it stays booked
    public async Task RefundWithUnknownOutcome_IsSettledByWhatMollieShows(int atMollie, int booked)
    {
        var payment = await PaidPayment();
        Mollie("paid", refunded: atMollie);
        _mollie.CreateRefundAsync("tr_1", 4m, "EUR", Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection lost"));

        await Assert.ThrowsAsync<HttpRequestException>(() => _refunds.RefundAsync(payment, 4m));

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
}
