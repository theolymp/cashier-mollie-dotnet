using CashierMollie.Data;
using CashierMollie.Extensions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace CashierMollie.Tests.Services;

/// <summary>
/// The registered TimeProvider drives the subscription lifecycle: cycles, trials, grace periods,
/// cancel paths and refunds. The clock is set in 2000, so any of these still reading the system
/// clock is decades off.
/// </summary>
public sealed class LifecycleClockTests : IDisposable
{
    private static readonly DateTimeOffset Start = new(2000, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly MovableClock _clock = new() { Now = Start };
    private ServiceProvider? _services;
    private FakeMollieClient _mollie = null!;

    public void Dispose() => _services?.Dispose();

    private sealed class MovableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private void Build(string engine = "MollieNative")
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CashierMollie:BillingEngine"] = engine,
            ["CashierMollie:WebhookUrl"] = "https://shop.example/cashier/webhook",
            ["CashierMollie:FirstPaymentRedirectUrl"] = "https://shop.example/done",
            ["CashierMollie:GracePeriodDays"] = "30",
            ["CashierMollie:SubscriptionSync:Enabled"] = "true",
            ["CashierMollie:Plans:pro:Amount"] = "10.00",
            ["CashierMollie:Plans:pro:Description"] = "Pro plan",
            ["CashierMollie:Plans:max:Amount"] = "20.00",
            ["CashierMollie:Plans:max:Description"] = "Max plan",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<TimeProvider>(_clock);
        string db = Guid.NewGuid().ToString();
        services.AddCashierMollie<string>(config, o => o.UseInMemoryDatabase(db));
        _mollie = services.AddFakeMollie(new FakeMollieClient { Time = _clock });
        _services = services.BuildServiceProvider();
    }

    private async Task<T> With<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = _services!.CreateScope();
        return await action(scope.ServiceProvider);
    }

    private Task<T> Cashier<T>(Func<ICashierService<string>, Task<T>> action) =>
        With(sp => action(sp.GetRequiredService<ICashierService<string>>()));

    private Task<Subscription<string>> LoadAsync(long id) => With(sp =>
        sp.GetRequiredService<CashierDbContext<string>>().Subscriptions.AsNoTracking().SingleAsync(s => s.Id == id));

    private Task<List<T>> All<T>() where T : class =>
        With(sp => sp.GetRequiredService<CashierDbContext<string>>().Set<T>().AsNoTracking().ToListAsync());

    private Task<bool> WebhookAsync(string paymentId) => With(async sp =>
    {
        await sp.GetRequiredService<IWebhookService>().HandlePaymentAsync(paymentId);
        return true;
    });

    private async Task<TestBillable> OwnerWithMandateAsync()
    {
        var customer = await _mollie.CreateCustomerAsync("Customer");
        return new TestBillable("u1", customer.Id, _mollie.AddMandate(customer.Id));
    }

    private Task<SubscriptionResult<string>> CreateAsync(IBillable<string> owner, int trialDays = 0) =>
        Cashier(c => c.NewSubscription(owner, "default", "pro").TrialDays(trialDays).CreateAsync());

    [Fact]
    public void TheModelAnswersForTheTimeGiven()
    {
        var sub = new Subscription<string> { Plan = "pro", EndsAt = Start, TrialEndsAt = Start };

        Assert.True(sub.IsActive(Start.AddTicks(-1)));
        Assert.True(sub.OnGracePeriod(Start.AddTicks(-1)));
        Assert.True(sub.OnTrial(Start.AddTicks(-1)));
        Assert.False(sub.IsEnded(Start.AddTicks(-1)));
        Assert.False(sub.IsActive(Start));
        Assert.False(sub.OnGracePeriod(Start));
        Assert.False(sub.OnTrial(Start));
        Assert.True(sub.IsEnded(Start));
    }

    [Fact]
    public async Task AOneOffChargeIsStampedOnTheClock()
    {
        Build();
        var owner = await OwnerWithMandateAsync();

        await Cashier(c => c.NewCharge(owner, 5m, "order-1").CreateAsync());

        Assert.Equal(Start, Assert.Single(await All<Payment<string>>()).CreatedAt);
    }

    [Theory]
    [InlineData("MollieNative")]
    [InlineData("Managed")]
    public async Task ATrialEndsAfterTheClock_AndIsSeenAsRunning(string engine)
    {
        Build(engine);
        var owner = await OwnerWithMandateAsync();

        var id = (await CreateAsync(owner, trialDays: 14)).Subscription.Id;

        Assert.Equal(Start.AddDays(14), (await LoadAsync(id)).TrialEndsAt);
        Assert.True(await Cashier(c => c.OnTrialAsync(owner, "default")));
        _clock.Now = Start.AddDays(15);
        Assert.False(await Cashier(c => c.OnTrialAsync(owner, "default")));
    }

    [Fact]
    public async Task ManagedCyclesAreScheduledAndProcessedOnTheClock()
    {
        Build("Managed");
        var owner = await OwnerWithMandateAsync();
        var id = (await CreateAsync(owner)).Subscription.Id;

        Assert.Equal(Start, (await LoadAsync(id)).CycleStartedAt);
        var item = Assert.Single(await All<OrderItem<string>>());
        Assert.Equal(Start.AddDays(30), item.ProcessAt);

        await With(async sp =>
        {
            var db = sp.GetRequiredService<CashierDbContext<string>>();
            (await db.OrderItems.SingleAsync()).UnitPrice = 10m;
            return await db.SaveChangesAsync();
        });

        Task<bool> ProcessAsync() => With(async sp =>
        {
            await ((ManagedBillingEngine<string>)sp.GetRequiredService<IBillingEngine<string>>()).ProcessDueItemsAsync();
            return true;
        });
        await ProcessAsync();
        Assert.Null(Assert.Single(await All<OrderItem<string>>()).ProcessedAt); // not due on the clock yet

        _clock.Now = Start.AddDays(31);
        await ProcessAsync();
        Assert.Equal(Start.AddDays(31), (await All<OrderItem<string>>()).Single(i => i.Id == item.Id).ProcessedAt);
    }

    [Theory]
    [InlineData("MollieNative")]
    [InlineData("Managed")]
    public async Task ACancelledSubscriptionRunsOutOnTheClock_AndResumesUntilThen(string engine)
    {
        Build(engine);
        var owner = await OwnerWithMandateAsync();
        var id = (await CreateAsync(owner)).Subscription.Id;

        _clock.Now = Start.AddDays(1);
        await Cashier(async c => { await c.CancelAsync(owner, "default"); return true; });

        var cancelled = await LoadAsync(id);
        Assert.Equal(engine == "Managed" ? Start.AddDays(30) : Start.AddMonths(1).Date, engine == "Managed" ? cancelled.EndsAt : cancelled.EndsAt!.Value.Date);
        Assert.True(await Cashier(c => c.OnGracePeriodAsync(owner, "default")));
        Assert.True(await Cashier(c => c.IsSubscribedAsync(owner, "default")));

        await Cashier(async c => { await c.ResumeAsync(owner, "default"); return true; });
        Assert.Equal(SubscriptionStatus.Active, (await LoadAsync(id)).Status);

        await Cashier(async c => { await c.CancelImmediatelyAsync(owner, "default"); return true; });
        Assert.Equal(Start.AddDays(1), (await LoadAsync(id)).EndsAt);
        Assert.False(await Cashier(c => c.IsSubscribedAsync(owner, "default")));
        await Assert.ThrowsAsync<CashierMollie.Exceptions.CashierException>(() => With(async sp =>
        {
            var sub = await sp.GetRequiredService<CashierDbContext<string>>().Subscriptions.SingleAsync(s => s.Id == id);
            await sp.GetRequiredService<IBillingEngine<string>>().ResumeSubscriptionAsync(sub);
            return true;
        }));
    }

    [Theory]
    [InlineData("MollieNative")]
    [InlineData("Managed")]
    public async Task ACancelledPendingSubscriptionEndsOnTheClock(string engine)
    {
        Build(engine);
        var owner = new TestBillable("u1");
        var id = (await CreateAsync(owner)).Subscription.Id;

        await Cashier(async c => { await c.CancelAsync(owner, "default"); return true; });

        Assert.Equal(Start, (await LoadAsync(id)).EndsAt);
    }

    [Theory]
    [InlineData("paid")]
    [InlineData("failed")]
    public async Task TheFirstPaymentWebhookStampsTheClock(string status)
    {
        Build();
        var id = (await CreateAsync(new TestBillable("u1"))).Subscription.Id;
        var payment = Assert.Single(await All<Payment<string>>());
        Assert.Equal(Start, payment.CreatedAt);
        _mollie.SetPaymentStatus(payment.MolliePaymentId, status);

        await WebhookAsync(payment.MolliePaymentId);

        var sub = await LoadAsync(id);
        var stored = Assert.Single(await All<Payment<string>>());
        if (status == "paid")
        {
            Assert.Equal(Start, sub.CycleStartedAt);
            Assert.Equal(Start, stored.PaidAt);
        }
        else
        {
            Assert.Equal(Start, sub.EndsAt);
        }
    }

    [Fact]
    public async Task ALaterCycleChargedByMollieStartsOnTheClock()
    {
        Build();
        var owner = await OwnerWithMandateAsync();
        var id = (await CreateAsync(owner)).Subscription.Id;
        var sub = await LoadAsync(id);
        _clock.Now = Start.AddMonths(1);
        var charge = _mollie.ChargeSubscription(sub.MollieSubscriptionId!);

        await WebhookAsync(charge.Id);

        Assert.Equal(Start.AddMonths(1), (await LoadAsync(id)).CycleStartedAt);
        Assert.Equal(Start.AddMonths(1), (await All<Payment<string>>()).Single(p => p.MolliePaymentId == charge.Id).CreatedAt);
    }

    [Fact]
    public async Task ASubscriptionCancelledAtMollieRunsOutOnTheClock()
    {
        Build();
        var owner = await OwnerWithMandateAsync();
        var id = (await CreateAsync(owner)).Subscription.Id;
        var sub = await LoadAsync(id);
        _mollie.SetSubscriptionStatus(owner.MollieCustomerId!, sub.MollieSubscriptionId!, "canceled");

        await With(sp => sp.GetRequiredService<SubscriptionSyncService<string>>().ProcessAsync());

        Assert.Equal(Start.AddMonths(1).Date, (await LoadAsync(id)).EndsAt!.Value.Date); // the paid time stays
    }

    [Fact]
    public async Task AnEarlyEndRefundsTheDaysUnusedOnTheClock()
    {
        Build();
        var owner = await OwnerWithMandateAsync();
        var id = (await CreateAsync(owner)).Subscription.Id;
        var first = Assert.Single(await All<Payment<string>>()).MolliePaymentId;
        _mollie.SetPaymentStatus(first, "paid");
        await WebhookAsync(first);
        _clock.Now = Start.AddDays(15);

        var result = await Cashier(c => c.CancelImmediatelyWithRefundAsync(owner, "default"));

        Assert.Equal(15, result.RemainingDays); // June: 30 days, 15 used
        Assert.Equal(Start.AddDays(15), (await LoadAsync(id)).EndsAt);
        Assert.Equal(Start.AddDays(15), Assert.Single(await All<RefundRequest<string>>()).CreatedAt);
    }

    [Fact]
    public async Task AnUpgradeEndsAndStartsOnTheClock()
    {
        Build();
        var owner = await OwnerWithMandateAsync();
        var id = (await CreateAsync(owner)).Subscription.Id;
        var first = Assert.Single(await All<Payment<string>>()).MolliePaymentId;
        _mollie.SetPaymentStatus(first, "paid");
        await WebhookAsync(first);
        _clock.Now = Start.AddDays(15);

        var result = await With(async sp =>
        {
            var old = await sp.GetRequiredService<CashierDbContext<string>>().Subscriptions.SingleAsync(s => s.Id == id);
            return await sp.GetRequiredService<ICashierService<string>>().UpgradeAsync(owner, "bigger", "max", [old]);
        });

        Assert.Equal(Start.AddDays(15), (await LoadAsync(id)).EndsAt);
        Assert.Equal(Start.AddDays(15), (await LoadAsync(result.Subscription.Id)).CycleStartedAt);
    }

    [Fact]
    public async Task ARefundIsRecordedAndSentOnTheClock()
    {
        Build();
        var owner = await OwnerWithMandateAsync();
        await CreateAsync(owner);
        var paymentId = Assert.Single(await All<Payment<string>>()).MolliePaymentId;
        _mollie.SetPaymentStatus(paymentId, "paid");

        await With(async sp =>
        {
            var payment = await sp.GetRequiredService<CashierDbContext<string>>().Payments.SingleAsync();
            return await sp.GetRequiredService<IRefundService<string>>().RefundAsync(payment, "key-1");
        });

        var request = Assert.Single(await All<RefundRequest<string>>());
        Assert.Equal(Start, request.CreatedAt);
        Assert.Equal(Start, request.SentAt);
    }
}
