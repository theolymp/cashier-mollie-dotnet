using CashierMollie.Data;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PaymentResponse = Mollie.Api.Models.Payment.Response.PaymentResponse;

namespace CashierMollie.Tests.Integration;

/// <summary>
/// The Managed billing run on a relational SQLite: its provider translates no DateTimeOffset
/// comparison or ordering, which InMemory does not show.
/// </summary>
public class ManagedSqliteTests
{
    [Fact]
    public async Task DueItemsAreChargedWithTheNewestMandate_AndLaterOnesWait()
    {
        using var database = new SqliteTestDatabase<string>();
        await using var db = database.NewContext();
        var now = DateTimeOffset.UtcNow;

        var sub = new Subscription<string>
        {
            OwnerId = "u1", Name = "default", Plan = "pro", MollieCustomerId = "cst_test",
            Status = SubscriptionStatus.Active, CycleStartedAt = now.AddDays(-30),
        };
        db.Subscriptions.Add(sub);
        await db.SaveChangesAsync();
        db.Payments.Add(Mandate("tr_old", "mdt_old"));
        await db.SaveChangesAsync();
        await Task.Delay(20);
        db.Payments.Add(Mandate("tr_new", "mdt_new"));
        db.OrderItems.Add(Item(sub.Id, 9.99m, now.AddHours(-1)));
        db.OrderItems.Add(Item(sub.Id, 4.99m, now.AddDays(1)));
        await db.SaveChangesAsync();

        var mollie = Substitute.For<IMollieClientService>();
        var paid = Substitute.For<PaymentResponse>();
        paid.Id = "tr_cycle";
        paid.Status = "pending";
        mollie.CreateRecurringPaymentAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(paid);
        var coupons = new CouponService<string>(
            db, Substitute.For<ICouponRepository>(), Substitute.For<ICashierEventDispatcher>());
        var engine = new ManagedBillingEngine<string>(
            db, mollie, Substitute.For<ICashierEventDispatcher>(),
            Options.Create(new CashierMollieOptions()),
            NullLogger<ManagedBillingEngine<string>>.Instance, coupons);

        await engine.ProcessDueItemsAsync();

        await mollie.Received(1).CreateRecurringPaymentAsync(
            "cst_test", "mdt_new", 9.99m, "EUR", Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>());
        Assert.Single(await db.OrderItems.AsNoTracking().Where(i => i.ProcessedAt != null).ToListAsync());
    }

    private static Payment<string> Mandate(string payment, string mandate) => new()
    {
        OwnerId = "u1", MolliePaymentId = payment, MollieMandateId = mandate, Status = "paid",
        Amount = 0.01m, Currency = "EUR",
    };

    private static OrderItem<string> Item(long subscription, decimal price, DateTimeOffset due) => new()
    {
        SubscriptionId = subscription, OwnerId = "u1", Description = "Pro", Currency = "EUR",
        UnitPrice = price, Quantity = 1, ProcessAt = due,
    };
}
