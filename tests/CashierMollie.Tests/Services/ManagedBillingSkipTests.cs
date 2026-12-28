using System.Diagnostics.Metrics;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mollie.Api.Models.Payment.Response;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CashierMollie.Tests.Services;

/// <summary>A due subscription that is not billed must show up in the counter.</summary>
public sealed class ManagedBillingSkipTests : IDisposable
{
    private readonly CashierDbContext<string> _db = TestDbContextFactory.Create();
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _dispatcher = Substitute.For<ICashierEventDispatcher>();
    private readonly ManagedBillingEngine<string> _engine;

    public ManagedBillingSkipTests() => _engine = new ManagedBillingEngine<string>(_db, _mollie, _dispatcher,
        Options.Create(new CashierMollieOptions { Currency = "EUR", WebhookUrl = "/cashier/webhook" }),
        NullLogger<ManagedBillingEngine<string>>.Instance,
        new CouponService<string>(_db, Substitute.For<ICouponRepository>(), _dispatcher));

    public void Dispose() => _db.Dispose();

    private static PaymentResponse Paid(string id)
    {
        var response = Substitute.For<PaymentResponse>();
        response.Id = id;
        response.Status = "paid";
        return response;
    }

    private async Task<OrderItem<string>> Due(string owner, string status = SubscriptionStatus.Active,
        string? customer = "cst_1", decimal price = 9.99m, bool mandate = true, bool processed = false)
    {
        var subscription = new Subscription<string>
        {
            OwnerId = owner,
            Name = "main",
            Plan = "pro",
            MollieCustomerId = customer,
            Status = status,
        };
        _db.Subscriptions.Add(subscription);
        await _db.SaveChangesAsync();
        var item = new OrderItem<string>
        {
            SubscriptionId = subscription.Id,
            OwnerId = owner,
            Description = "pro",
            Currency = "EUR",
            UnitPrice = price,
            Quantity = 1,
            ProcessAt = DateTimeOffset.UtcNow.AddDays(-1),
            ProcessedAt = processed ? DateTimeOffset.UtcNow : null,
        };
        _db.OrderItems.Add(item);
        if (mandate)
        {
            _db.Payments.Add(new Payment<string>
            {
                OwnerId = owner,
                MolliePaymentId = "tr_first_" + owner,
                MollieMandateId = "mdt_1",
                Status = "paid",
                Amount = 0.01m,
                Currency = "EUR",
            });
        }
        await _db.SaveChangesAsync();
        return item;
    }

    /// <summary>The reasons this test's own run counted; other tests share the meter.</summary>
    private async Task<List<string>> Run()
    {
        var reasons = new List<string>();
        var mine = new AsyncLocal<bool> { Value = true };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == "CashierMollie" && instrument.Name == "cashier.billing.skipped")
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            if (mine.Value)
                reasons.Add((string)tags.ToArray().Single(t => t.Key == "reason").Value!);
        });
        listener.Start();
        await _engine.ProcessDueItemsAsync();
        return reasons;
    }

    [Theory]
    [InlineData(SubscriptionStatus.PastDue, "cst_1", 9.99, true, "past_due")]
    [InlineData(SubscriptionStatus.Cancelled, "cst_1", 9.99, true, "cancelled")]
    [InlineData(SubscriptionStatus.Pending, "cst_1", 9.99, true, "pending")]
    [InlineData(SubscriptionStatus.Active, null, 9.99, true, "no_customer")]
    [InlineData(SubscriptionStatus.Active, "cst_1", 9.99, false, "no_mandate")]
    [InlineData(SubscriptionStatus.Active, "cst_1", 0, true, "unpriced")]
    public async Task ASkippedDueItem_IsCounted(string status, string? customer, double price,
        bool mandate, string reason)
    {
        await Due("u1", status, customer, (decimal)price, mandate);

        Assert.Equal([reason], await Run());
    }

    [Fact]
    public async Task AnActiveSubscriptionWithoutAPendingItem_IsCounted()
    {
        await Due("u1", processed: true);

        Assert.Equal(["no_pending_item"], await Run());
    }

    [Fact]
    public async Task AThrowingEventHandler_DoesNotStopTheOtherDueItems()
    {
        await Due("u1", customer: "cst_bad");
        await Due("u2", customer: "cst_good");
        _mollie.CreateRecurringPaymentAsync("cst_bad", default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(call => call.ArgAt<string>(0) == "cst_bad"
                ? throw new InvalidOperationException("boom")
                : Task.FromResult(Paid("tr_good")));
        _dispatcher.DispatchAsync(Arg.Any<OrderPaymentFailed<string>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("handler"));

        var reasons = await Run();

        Assert.Equal(["failed"], reasons);
        Assert.Contains(_db.Payments, p => p.MolliePaymentId == "tr_good");
    }
}
