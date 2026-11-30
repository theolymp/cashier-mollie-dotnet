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
/// Two Managed engines on one database, as two instances of a consumer: an order item is charged
/// once. Each instance has its own context. On PostgreSQL every case runs; InMemory checks the
/// RowVersion too but has no transactions (a failed save leaves its earlier rows written), so it
/// runs only the case where the losing instance has nothing to undo. SQLite cannot run the
/// engine's DateTimeOffset query.
/// </summary>
public sealed class ManagedClaimTests
{
    private Func<CashierDbContext<string>> _newContext = new SharedDb().NewContext;
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _events = Substitute.For<ICashierEventDispatcher>();
    private readonly IOptions<CashierMollieOptions> _options = Options.Create(new CashierMollieOptions
    {
        BillingEngine = BillingEngineType.Managed,
        WebhookUrl = "https://example.test/cashier/webhook",
    });

    private sealed class SharedDb
    {
        private readonly string _name = Guid.NewGuid().ToString();

        public CashierDbContext<string> NewContext() => new(
            new DbContextOptionsBuilder<CashierDbContext<string>>().UseInMemoryDatabase(_name).Options);
    }

    private ManagedBillingEngine<string> Engine(CashierDbContext<string> db, ICouponService<string>? coupons = null)
    {
        if (coupons is null)
        {
            coupons = Substitute.For<ICouponService<string>>();
            coupons.CalculateActiveDiscountAsync(default!, default!, default, default, default)
                .ReturnsForAnyArgs(CouponDiscount.None);
        }
        return new ManagedBillingEngine<string>(db, _mollie, _events, _options,
            NullLogger<ManagedBillingEngine<string>>.Instance, coupons);
    }

    private static PaymentResponse Payment(string id)
    {
        var payment = Substitute.For<PaymentResponse>();
        payment.Id = id;
        payment.Status = "pending";
        return payment;
    }

    private async Task SeedDueAsync(string owner = "u1")
    {
        await using var db = _newContext();
        var sub = new Subscription<string>
        {
            OwnerId = owner, Name = "default", Plan = "pro", MollieCustomerId = "cst_" + owner,
            Status = SubscriptionStatus.Active, CycleStartedAt = DateTimeOffset.UtcNow.AddDays(-30),
        };
        db.Subscriptions.Add(sub);
        await db.SaveChangesAsync();
        db.Payments.Add(new Payment<string>
        {
            OwnerId = owner, SubscriptionId = sub.Id, MolliePaymentId = "tr_first_" + owner,
            MollieMandateId = "mdt_1", Status = "paid", Amount = 0.01m, Currency = "EUR",
        });
        db.OrderItems.Add(new OrderItem<string>
        {
            SubscriptionId = sub.Id, OwnerId = owner, Description = "Pro plan", Currency = "EUR",
            UnitPrice = 29m, Quantity = 1, ProcessAt = DateTimeOffset.UtcNow.AddMinutes(-1),
        });
        await db.SaveChangesAsync();
    }

    private int MollieCalls() => _mollie.ReceivedCalls()
        .Count(c => c.GetMethodInfo().Name == nameof(IMollieClientService.CreateRecurringPaymentAsync));

    private async Task AssertChargedOnceAsync()
    {
        await using var verify = _newContext();
        Assert.Equal(1, await verify.Payments.CountAsync(p => !p.MolliePaymentId!.StartsWith("tr_first")));
        Assert.Equal(1, await verify.OrderItems.CountAsync(i => i.ProcessedAt != null));
        Assert.Equal(1, await verify.OrderItems.CountAsync(i => i.ProcessedAt == null)); // the next cycle
        Assert.Equal(1, await verify.Orders.CountAsync());
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(OrderPaymentFailed<string>)!, default);
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(ChargeRecordingFailed<string>)!, default);
    }

    [Fact]
    public Task TwoInstancesWithTheSameItemChargeItOnce_InMemory() => TwoInstancesWithTheSameItem();

    [RequiresPostgresFact]
    public Task TwoInstancesWithTheSameItemChargeItOnce_Postgres() => OnPostgres(TwoInstancesWithTheSameItem);

    [RequiresPostgresFact]
    public Task AnInstanceThatClaimedLaterAndGotThePaymentRecordsItOnce_Postgres() => OnPostgres(LaterClaimGetsThePayment);

    [RequiresPostgresFact]
    public Task AnInstanceThatClaimedLaterAndGotAConflictLeavesTheChargeToTheFirst_Postgres() => OnPostgres(LaterClaimGetsAConflict);

    [Fact]
    public Task AnInstanceThatLosesTwoClaimsReportsNoFailure_InMemory() => LosesTwoClaims();

    [RequiresPostgresFact]
    public Task AnInstanceThatLosesTwoClaimsReportsNoFailure_Postgres() => OnPostgres(LosesTwoClaims);

    [RequiresPostgresFact]
    public Task AStatusSetWhileTheChargeRunsIsKept_Postgres() => OnPostgres(StatusSetDuringCharge);

    // Mollie accepted the charge and something after it throws (here the consumer's handler for
    // OrderProcessed). The payment exists, so no OrderPaymentFailed is reported for it.
    [Fact]
    public async Task AFailureAfterTheChargeIsNotReportedAsAFailedPayment()
    {
        await SeedDueAsync();
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Payment("tr_a"));
        _events.DispatchAsync(Arg.Any<OrderProcessed<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("handler failed")));

        await using var db = _newContext();
        await Engine(db).ProcessDueItemsAsync();

        await _events.Received(1).DispatchAsync(Arg.Any<OrderProcessed<string>>(), Arg.Any<CancellationToken>());
        await AssertChargedOnceAsync(); // includes: no OrderPaymentFailed
    }

    // The first item's charge save fails for good (its payment id already exists: a unique
    // violation). The second item is charged and recorded normally, and no failure is reported:
    // the first was charged, the second's save must not carry the first's pending rows.
    [RequiresPostgresFact]
    public Task AFailedChargeSaveDoesNotFailTheNextItem_Postgres() => OnPostgres(async () =>
    {
        await SeedDueAsync("u1");
        await SeedDueAsync("u2");
        await using (var db = _newContext())
        {
            var sub2 = await db.Subscriptions.SingleAsync(s => s.OwnerId == "u2");
            db.Payments.Add(new Payment<string>
            {
                OwnerId = "u2", SubscriptionId = sub2.Id, MolliePaymentId = "tr_dup",
                Status = "paid", Amount = 1m, Currency = "EUR",
            });
            await db.SaveChangesAsync();
        }
        _mollie.CreateRecurringPaymentAsync("cst_u1", default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(ci => Payment((string)ci[0] == "cst_u1" ? "tr_dup" : "tr_ok"));

        await using var dbA = _newContext();
        await Engine(dbA).ProcessDueItemsAsync();

        Assert.Equal(2, MollieCalls());
        await using var verify = _newContext();
        Assert.Equal(1, await verify.Payments.CountAsync(p => p.MolliePaymentId == "tr_ok"));
        Assert.Equal(1, await verify.OrderItems.CountAsync(i => i.ProcessedAt != null));
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(OrderPaymentFailed<string>)!, default);

        // The first item was charged and not stored: reported once, with Mollie's payment id.
        var u1Item = await verify.OrderItems.SingleAsync(i => i.OwnerId == "u1");
        await _events.Received(1).DispatchAsync(Arg.Any<ChargeRecordingFailed<string>>(), Arg.Any<CancellationToken>());
        await _events.Received(1).DispatchAsync(
            Arg.Is<ChargeRecordingFailed<string>>(e => e.OrderItemId == u1Item.Id && e.MolliePaymentId == "tr_dup"
                && e.Amount == 29m && e.Currency == "EUR" && e.OwnerId == "u1" && e.SubscriptionId == u1Item.SubscriptionId),
            Arg.Any<CancellationToken>());
        Assert.Null(u1Item.ProcessedAt); // still due
    });

    private async Task OnPostgres(Func<Task> scenario)
    {
        await using var pg = await PostgresTestServer.CreateAsync<string>();
        _newContext = pg.NewContext;
        await scenario();
    }

    private async Task TwoInstancesWithTheSameItem()
    {
        await SeedDueAsync();
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(Payment("tr_b"));

        await using var dbA = _newContext();
        await using var dbB = _newContext();
        var engineB = Engine(dbB);

        // A has loaded the item when B runs its whole pass: both hold the same version.
        var couponsA = Substitute.For<ICouponService<string>>();
        couponsA.CalculateActiveDiscountAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(async _ =>
            {
                await engineB.ProcessDueItemsAsync();
                return CouponDiscount.None;
            });

        await Engine(dbA, couponsA).ProcessDueItemsAsync();

        Assert.Equal(1, MollieCalls()); // B charged; A stopped at its claim, before Mollie
        await AssertChargedOnceAsync();
    }

    private async Task LaterClaimGetsThePayment()
    {
        await SeedDueAsync();
        await using var dbA = _newContext();
        await using var dbB = _newContext();
        var engineB = Engine(dbB);

        // B loads the item after A's claim, while A waits for Mollie. Same Idempotency-Key, so
        // Mollie answers B with A's payment.
        int calls = 0;
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    await engineB.ProcessDueItemsAsync();
                return Payment("tr_a");
            });

        await Engine(dbA).ProcessDueItemsAsync();

        Assert.Equal(2, MollieCalls());
        await AssertChargedOnceAsync();
    }

    private async Task LaterClaimGetsAConflict()
    {
        await SeedDueAsync();
        await using var dbA = _newContext();
        await using var dbB = _newContext();
        var engineB = Engine(dbB);

        // As before, but Mollie answers B with 409: A's request with the same key is still running.
        int calls = 0;
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    await engineB.ProcessDueItemsAsync();
                    return Payment("tr_a");
                }
                throw new FakeMollieException("A request with this key is in progress.", 409);
            });

        await Engine(dbA).ProcessDueItemsAsync();

        Assert.Equal(2, MollieCalls());
        await AssertChargedOnceAsync(); // A saved over B's claim
    }

    // Two lost claims in one pass: neither reports a failed payment, and the second claim's save
    // is not disturbed by the first item.
    private async Task LosesTwoClaims()
    {
        await SeedDueAsync("u1");
        await SeedDueAsync("u2");
        int n = 0;
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(_ => Payment("tr_b" + Interlocked.Increment(ref n)));

        await using var dbA = _newContext();
        await using var dbB = _newContext();
        var engineB = Engine(dbB);
        var couponsA = Substitute.For<ICouponService<string>>();
        bool ran = false;
        couponsA.CalculateActiveDiscountAsync(default!, default!, default, default, default)
            .ReturnsForAnyArgs(async _ =>
            {
                if (!ran)
                {
                    ran = true;
                    await engineB.ProcessDueItemsAsync();
                }
                return CouponDiscount.None;
            });

        await Engine(dbA, couponsA).ProcessDueItemsAsync();

        Assert.Equal(2, MollieCalls()); // both by B
        await using var verify = _newContext();
        Assert.Equal(2, await verify.Payments.CountAsync(p => !p.MolliePaymentId!.StartsWith("tr_first")));
        await _events.DidNotReceiveWithAnyArgs().DispatchAsync(default(OrderPaymentFailed<string>)!, default);
    }

    // A webhook marks the subscription past_due while its charge runs. The charge is recorded and
    // the cycle moves on, but the status the webhook stored stays.
    private async Task StatusSetDuringCharge()
    {
        await SeedDueAsync();
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(async _ =>
            {
                await using var webhook = _newContext();
                var sub = await webhook.Subscriptions.SingleAsync();
                sub.Status = SubscriptionStatus.PastDue;
                await webhook.SaveChangesAsync();
                return Payment("tr_a");
            });

        await using var dbA = _newContext();
        await Engine(dbA).ProcessDueItemsAsync();

        await AssertChargedOnceAsync();
        await using var verify = _newContext();
        var stored = await verify.Subscriptions.SingleAsync();
        Assert.Equal(SubscriptionStatus.PastDue, stored.Status);
        Assert.True(stored.CycleStartedAt > DateTimeOffset.UtcNow.AddMinutes(-5));
    }
}
