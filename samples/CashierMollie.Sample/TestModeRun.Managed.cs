using CashierMollie.Data;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Mollie.Api.Client.Abstract;

namespace CashierMollie.Sample;

/// <summary>The scenarios without a Mollie subscription: the Managed engine and one-off charges.</summary>
internal static partial class TestModeRun
{
    private const decimal OnceAmount = 3.33m;

    private static async Task StartOwnAsync(IServiceProvider sp, string scenario, Customer customer)
    {
        var db = sp.GetRequiredService<SampleDbContext>();
        var cashier = sp.GetRequiredService<ICashierService<int>>();
        customer.Scenario = scenario;
        await db.SaveChangesAsync();

        if (scenario == "once")
        {
            var first = await cashier.NewCharge(customer, OnceAmount, OnceKey(customer)).WithDescription("Testlauf Einmalzahlung").CreateAsync();
            var again = await cashier.NewCharge(customer, OnceAmount, OnceKey(customer)).WithDescription("Testlauf Einmalzahlung").CreateAsync();
            await CheckAsync(db, scenario, "sent twice: same payment", first.Payment.MolliePaymentId, again.Payment.MolliePaymentId);
            await CheckAsync(db, scenario, "payments at Mollie", 1, (await PaymentsAtMollieAsync(sp, customer)).Count);
            return;
        }

        var builder = cashier.NewSubscription(customer, Sub, "pro");
        if (scenario == "coupon")
            builder = builder.WithCoupon("TESTMODE100");
        var result = await builder.CreateAsync();

        // Managed: the application prices the order item. It is due at once here, not in 30 days.
        var prices = sp.GetRequiredService<IPlanPriceResolver<int>>();
        var pro = await prices.ResolveAsync(customer.Id, "pro");
        await PriceAndMakeDueAsync(sp, result.Subscription.Id, pro.Net);

        if (scenario == "managedswap")
        {
            var starter = await prices.ResolveAsync(customer.Id, "starter");
            await cashier.SwapAsync(customer, Sub, "starter", new SwapOptions { UnitPrice = starter.Net });
        }

        await sp.GetRequiredService<IBillingEngine<int>>().ProcessDueItemsAsync();

        if (scenario == "coupon")
        {
            await CheckAsync(db, scenario, "free cycle: payments at Mollie", 0, (await PaymentsAtMollieAsync(sp, customer)).Count);
            var after = await cashier.GetSubscriptionAsync(customer, Sub);
            await CheckAsync(db, scenario, "subscription goes on", SubscriptionStatus.Active, after!.Status);
            // The next cycle, due now: the coupon is used up.
            await PriceAndMakeDueAsync(sp, after.Id, price: null);
            await sp.GetRequiredService<IBillingEngine<int>>().ProcessDueItemsAsync();
        }
    }

    private static async Task AdvanceOwnAsync(IServiceProvider sp, Customer c)
    {
        var db = sp.GetRequiredService<SampleDbContext>();
        var billing = sp.GetRequiredService<CashierDbContext<int>>();
        var cashier = sp.GetRequiredService<ICashierService<int>>();
        var mollie = sp.GetRequiredService<IMollieClientService>();
        var prices = sp.GetRequiredService<IPlanPriceResolver<int>>();
        string s = c.Scenario!;

        var payment = await billing.Payments.Where(p => p.OwnerId == c.Id).OrderBy(p => p.Id).FirstOrDefaultAsync();
        if (payment == null)
        {
            Console.WriteLine($"[{s}] no payment recorded -- start the scenario again.");
            return;
        }

        if (!await ReachedAsync(mollie, s, payment, "paid"))
            return;

        var atMollie = await PaymentsAtMollieAsync(sp, c);
        await CheckAsync(db, s, "payments at Mollie", 1, atMollie.Count);
        decimal expected = s switch
        {
            "once" => OnceAmount,
            "managedswap" => (await prices.ResolveAsync(c.Id, "starter")).Net, // Managed charges UnitPrice as is
            _ => (await prices.ResolveAsync(c.Id, "pro")).Net,
        };
        await CheckAsync(db, s, "amount at Mollie", expected, atMollie.FirstOrDefault());

        if (s == "once")
        {
            var again = await cashier.NewCharge(c, OnceAmount, OnceKey(c)).WithDescription("Testlauf Einmalzahlung").CreateAsync();
            await CheckAsync(db, s, "sent again after paid: same payment", payment.MolliePaymentId, again.Payment.MolliePaymentId);
            await CheckAsync(db, s, "still one payment at Mollie", 1, (await PaymentsAtMollieAsync(sp, c)).Count);
        }
        else
        {
            var sub = await cashier.GetSubscriptionAsync(c, Sub);
            await CheckAsync(db, s, "plan", s == "managedswap" ? "starter" : "pro", sub!.Plan);
        }

        c.Step = Scenarios[s].Done;
        await db.SaveChangesAsync();
    }

    private static string OnceKey(Customer c) => $"testmode-once-{c.MollieCustomerId}";

    /// <summary>Prices the pending order item of a Managed subscription (if given) and makes it due.</summary>
    private static async Task PriceAndMakeDueAsync(IServiceProvider sp, long subscriptionId, decimal? price)
    {
        var billing = sp.GetRequiredService<CashierDbContext<int>>();
        var item = await billing.OrderItems.SingleAsync(i => i.SubscriptionId == subscriptionId && i.ProcessedAt == null);
        if (price is { } value)
            item.UnitPrice = value;
        item.ProcessAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        await billing.SaveChangesAsync();
    }

    private static async Task<List<decimal>> PaymentsAtMollieAsync(IServiceProvider sp, Customer c)
    {
        var list = (await sp.GetRequiredService<IPaymentClient>().GetPaymentListAsync(limit: 250)).EnsureSuccess();
        return list.Items.Where(p => p.CustomerId == c.MollieCustomerId).Select(p => p.Amount.Value).ToList();
    }
}
