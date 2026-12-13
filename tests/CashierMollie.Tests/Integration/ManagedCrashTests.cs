using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mollie.Api.Models.Payment.Response;
using NSubstitute;

namespace CashierMollie.Tests.Integration;

/// <summary>
/// The process stops between Mollie's answer and the save: the charge exists at Mollie, the
/// database does not know it. The first instance's pass never gets past the call (the answer never
/// reaches it, so nothing after the call runs), Mollie's one-hour Idempotency-Key window passes,
/// and a second instance with its own context runs. It must record the existing payment, not
/// charge again, and lose nothing.
/// </summary>
public sealed class ManagedCrashTests
{
    private Func<CashierDbContext<string>> _newContext = InMemory();
    private readonly FakeMollieClient _fake = new();
    private bool _listingFails;
    private string _listingError = "Mollie unreachable";
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _events = Substitute.For<ICashierEventDispatcher>();
    private readonly IOptions<CashierMollieOptions> _options = Options.Create(new CashierMollieOptions
    {
        BillingEngine = BillingEngineType.Managed,
        WebhookUrl = "https://example.test/cashier/webhook",
    });

    private static Func<CashierDbContext<string>> InMemory()
    {
        var name = Guid.NewGuid().ToString();
        return () => new CashierDbContext<string>(
            new DbContextOptionsBuilder<CashierDbContext<string>>().UseInMemoryDatabase(name).Options);
    }

    private ManagedBillingEngine<string> Engine(CashierDbContext<string> db)
    {
        var coupons = Substitute.For<ICouponService<string>>();
        coupons.CalculateActiveDiscountAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(CouponDiscount.None);
        return new ManagedBillingEngine<string>(db, _mollie, _events, _options,
            NullLogger<ManagedBillingEngine<string>>.Instance, coupons);
    }

    [Fact]
    public Task ACrashBetweenTheChargeAndTheSave_ChargesOnceAndLosesNothing_InMemory() => CrashAfterTheCharge();

    [RequiresPostgresFact]
    public async Task ACrashBetweenTheChargeAndTheSave_ChargesOnceAndLosesNothing_Postgres()
    {
        await using var pg = await PostgresTestServer.CreateAsync<string>();
        _newContext = pg.NewContext;
        await CrashAfterTheCharge();
    }

    [Fact]
    public async Task ARecoveredChargeIsRecordedWithTheAmountMollieHolds()
    {
        var charged = await RunTheFirstProcessUntilItDiesAsync();
        _fake.ForgetIdempotencyKeys();
        await using (var reprice = _newContext())
        {
            (await reprice.OrderItems.SingleAsync()).UnitPrice = 35m; // repriced after the crash
            await reprice.SaveChangesAsync();
        }

        await using (var db = _newContext())
            await Engine(db).ProcessDueItemsAsync();

        Assert.Single(_fake.Payments);
        await using var verify = _newContext();
        Assert.Equal(29m, (await verify.Payments.SingleAsync(p => p.MolliePaymentId == charged.Id)).Amount);
        Assert.Equal(29m, (await verify.Orders.SingleAsync()).Total);
    }

    [Fact]
    public async Task WhenMollieCannotBeAsked_TheInterruptedItemIsNotChargedAgain()
    {
        await RunTheFirstProcessUntilItDiesAsync();
        _fake.ForgetIdempotencyKeys();
        _listingFails = true;

        await using (var db = _newContext())
            await Engine(db).ProcessDueItemsAsync();

        Assert.Single(_fake.Payments);
        await using var verify = _newContext();
        var item = await verify.OrderItems.SingleAsync();
        Assert.Null(item.ProcessedAt); // still due, asked again on the next pass
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(OrderPaymentFailed<string>)!, default);
    }

    [Fact]
    public async Task WhenMollieCannotBeAskedForGood_ChargeLookupFailedIsDispatchedExactlyOnce()
    {
        _options.Value.ChargeLookupMaxAttempts = 3;
        await RunTheFirstProcessUntilItDiesAsync();
        _fake.ForgetIdempotencyKeys();
        _listingFails = true;

        async Task PassAsync()
        {
            await using var db = _newContext();
            await Engine(db).ProcessDueItemsAsync();
        }

        await PassAsync();
        await PassAsync();
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(ChargeLookupFailed<string>)!, default);

        await PassAsync(); // the third failure in a row
        await PassAsync();
        await PassAsync();

        string customerId;
        long itemId;
        await using (var verify = _newContext())
        {
            customerId = (await verify.Subscriptions.SingleAsync()).MollieCustomerId!;
            itemId = (await verify.OrderItems.SingleAsync()).Id;
        }
        await _events.Received(1).DispatchAsync(Arg.Any<ChargeLookupFailed<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(
            Arg.Is<ChargeLookupFailed<string>>(e => e.OrderItemId == itemId && e.MollieCustomerId == customerId
                && e.Attempts == 3 && e.Error.Contains("Mollie unreachable", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
        Assert.Single(_fake.Payments); // never charged while the answer was missing

        // Mollie answers again: the payment it holds is recorded, nothing is charged twice.
        _listingFails = false;
        await PassAsync();
        Assert.Single(_fake.Payments);
        await using var after = _newContext();
        Assert.NotNull((await after.OrderItems.OrderBy(i => i.Id).FirstAsync()).ProcessedAt);
        await _events.Received(1).DispatchAsync(Arg.Any<ChargeLookupFailed<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ChargeLookupFailed_CarriesABoundedError()
    {
        // A client's message can carry a whole API response; handlers forward it to alerting.
        _options.Value.ChargeLookupMaxAttempts = 1;
        _listingError = new string('x', 5000);
        await RunTheFirstProcessUntilItDiesAsync();
        _fake.ForgetIdempotencyKeys();
        _listingFails = true;

        await using (var db = _newContext())
            await Engine(db).ProcessDueItemsAsync();

        await _events.Received(1).DispatchAsync(
            Arg.Is<ChargeLookupFailed<string>>(e => e.Error.Length == 200
                && e.Error.StartsWith("System.Net.Http.HttpRequestException: xxx", StringComparison.Ordinal)),
            Arg.Any<CancellationToken>());
    }

    private async Task CrashAfterTheCharge()
    {
        var charged = await RunTheFirstProcessUntilItDiesAsync();

        // More than an hour later: Mollie no longer answers a repeat with the first payment.
        _fake.ForgetIdempotencyKeys();

        await using (var db = _newContext())
            await Engine(db).ProcessDueItemsAsync();

        // Nothing charged twice.
        Assert.Equal(charged.Id, Assert.Single(_fake.Payments).Id);

        // Nothing lost: the payment Mollie holds is recorded, the item consumed, the next cycle
        // scheduled, and no failure reported for a payment that exists.
        await using var verify = _newContext();
        var payment = await verify.Payments.SingleAsync(p => p.MolliePaymentId == charged.Id);
        Assert.Equal(29m, payment.Amount);
        var items = await verify.OrderItems.OrderBy(i => i.Id).ToListAsync();
        Assert.Equal(2, items.Count);
        Assert.Equal(charged.Id, items[0].MolliePaymentId);
        Assert.NotNull(items[0].ProcessedAt);
        Assert.Null(items[1].ProcessedAt);
        Assert.Equal(1, await verify.Orders.CountAsync());
        await _events.Received(1).DispatchAsync(Arg.Any<OrderProcessed<string>>(), Arg.Any<CancellationToken>());
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(OrderPaymentFailed<string>)!, default);
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(ChargeRecordingFailed<string>)!, default);
    }

    /// <summary>
    /// Seeds a due item and runs the first instance until Mollie has created the charge. Its answer
    /// never returns, so the pass is left hanging there, as a process that died at that point.
    /// </summary>
    private async Task<PaymentResponse> RunTheFirstProcessUntilItDiesAsync()
    {
        var customer = await _fake.CreateCustomerAsync("u1");
        var mandate = _fake.AddMandate(customer.Id);
        await using (var seed = _newContext())
        {
            var sub = new Subscription<string>
            {
                OwnerId = "u1", Name = "default", Plan = "pro", MollieCustomerId = customer.Id,
                Status = SubscriptionStatus.Active, CycleStartedAt = DateTimeOffset.UtcNow.AddDays(-30),
            };
            seed.Subscriptions.Add(sub);
            await seed.SaveChangesAsync();
            seed.Payments.Add(new Payment<string>
            {
                OwnerId = "u1", SubscriptionId = sub.Id, MolliePaymentId = "tr_first",
                MollieMandateId = mandate, Status = "paid", Amount = 0.01m, Currency = "EUR",
            });
            seed.OrderItems.Add(new OrderItem<string>
            {
                SubscriptionId = sub.Id, OwnerId = "u1", Description = "Pro plan", Currency = "EUR",
                UnitPrice = 29m, Quantity = 1, ProcessAt = DateTimeOffset.UtcNow.AddMinutes(-1),
            });
            await seed.SaveChangesAsync();
        }

        var died = new TaskCompletionSource<PaymentResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(async call =>
            {
                var payment = await _fake.CreateRecurringPaymentAsync(call.ArgAt<string>(0), call.ArgAt<string>(1),
                    call.ArgAt<decimal>(2), call.ArgAt<string>(3), call.ArgAt<string>(4), call.ArgAt<string>(5),
                    call.ArgAt<IReadOnlyDictionary<string, string>?>(6));
                if (Interlocked.Increment(ref calls) == 1)
                {
                    died.SetResult(payment);
                    await Task.Delay(Timeout.Infinite, CancellationToken.None);
                }
                return payment;
            });
        _mollie.FindCustomerPaymentAsync(default!, default!, default!, default, default)
            .ReturnsForAnyArgs(call => _listingFails
                ? throw new HttpRequestException(_listingError)
                : _fake.FindCustomerPaymentAsync(call.ArgAt<string>(0), call.ArgAt<string>(1),
                    call.ArgAt<string>(2), call.ArgAt<DateTimeOffset>(3)));

        // Never awaited and never disposed: this instance is gone.
        var first = Engine(_newContext()).ProcessDueItemsAsync();
        var charged = await died.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(first.IsCompleted);

        await using (var check = _newContext())
            Assert.Null((await check.OrderItems.SingleAsync()).MolliePaymentId); // the database does not know it

        return charged;
    }
}
