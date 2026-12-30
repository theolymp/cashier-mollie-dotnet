using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Mollie.Api.Models.Payment.Response;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace CashierMollie.Tests.Services;

public class WebhookServiceTests : IDisposable
{
    private readonly CashierDbContext<string> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly WebhookService<string> _sut;

    public WebhookServiceTests()
    {
        _db = TestDbContextFactory.Create();
        _mollieClient = Substitute.For<IMollieClientService>();
        _eventDispatcher = Substitute.For<ICashierEventDispatcher>();
        _sut = new WebhookService<string>(_db, _mollieClient, _eventDispatcher, Microsoft.Extensions.Options.Options.Create(new CashierMollieOptions()), NullLogger<WebhookService<string>>.Instance);
    }

    private static PaymentResponse MockPaymentResponse(string id, string status, string? mandateId = null)
    {
        var response = Substitute.For<PaymentResponse>();
        response.Id = id;
        response.Status = status;
        response.MandateId = mandateId;
        return response;
    }

    [Fact]
    public async Task HandlePaymentAsync_PaidPayment_UpdatesLocalRecord()
    {
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_test",
            Status = "open",
            Amount = 9.99m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_test", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_test", "paid", "mdt_test"));

        await _sut.HandlePaymentAsync("tr_test");

        var updated = await _db.Payments.FindAsync(localPayment.Id);
        Assert.Equal("paid", updated!.Status);
        Assert.Equal("mdt_test", updated.MollieMandateId);
        Assert.NotNull(updated.PaidAt);
    }

    [Theory]
    [InlineData("paid", true)]
    [InlineData("failed", false)]
    public async Task HandlePaymentAsync_OrderOfThePayment_FollowsItsStatus(string status, bool processed)
    {
        _db.Payments.Add(new Payment<string> { OwnerId = "user-1", MolliePaymentId = "tr_o", Status = "open", Amount = 3m });
        _db.Orders.Add(new Order<string> { OwnerId = "user-1", MolliePaymentId = "tr_o", Currency = "EUR", Total = 3m });
        await _db.SaveChangesAsync();
        var response = MockPaymentResponse("tr_o", status);
        _mollieClient.GetPaymentAsync("tr_o", Arg.Any<CancellationToken>()).Returns(response);

        await _sut.HandlePaymentAsync("tr_o");
        DateTimeOffset? first = _db.Orders.Single().ProcessedAt;
        await _sut.HandlePaymentAsync("tr_o");

        Assert.Equal(status, _db.Orders.Single().MolliePaymentStatus);
        Assert.Equal(processed, first.HasValue);
        Assert.Equal(first, _db.Orders.Single().ProcessedAt);
    }

    [Fact]
    public async Task HandlePaymentAsync_MollieDoesNotAnswer_ThrowsAndTheRetryWorks()
    {
        _db.Payments.Add(new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_slow",
            Status = "open",
            Amount = 9.99m,
        });
        await _db.SaveChangesAsync();
        var paid = MockPaymentResponse("tr_slow", "paid");
        _mollieClient.GetPaymentAsync("tr_slow", Arg.Any<CancellationToken>())
            .Returns(_ => throw new TaskCanceledException("timeout"), _ => Task.FromResult(paid));

        // Thrown, so the middleware answers 500 and Mollie calls again.
        await Assert.ThrowsAsync<TaskCanceledException>(() => _sut.HandlePaymentAsync("tr_slow"));
        Assert.Equal("open", _db.Payments.Single().Status);

        await _sut.HandlePaymentAsync("tr_slow");

        Assert.Equal("paid", _db.Payments.Single().Status);
    }

    [Fact]
    public async Task HandlePaymentAsync_FailedPayment_SetsFailedAt()
    {
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_fail",
            Status = "open",
            Amount = 9.99m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_fail", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_fail", "failed"));

        await _sut.HandlePaymentAsync("tr_fail");

        var updated = await _db.Payments.FindAsync(localPayment.Id);
        Assert.Equal("failed", updated!.Status);
        Assert.NotNull(updated.FailedAt);
    }

    [Fact]
    public async Task HandlePaymentAsync_PaidPayment_DispatchesEvent()
    {
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_evt",
            Status = "open",
            Amount = 9.99m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_evt", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_evt", "paid"));

        await _sut.HandlePaymentAsync("tr_evt");

        await _eventDispatcher.Received(1).DispatchAsync(
            Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandlePaymentAsync_FailedPayment_DispatchesFailedEvent()
    {
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_fail_evt",
            Status = "open",
            Amount = 9.99m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_fail_evt", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_fail_evt", "failed"));

        await _sut.HandlePaymentAsync("tr_fail_evt");

        await _eventDispatcher.Received(1).DispatchAsync(
            Arg.Any<OrderPaymentFailed<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandlePaymentAsync_UnknownPayment_DoesNothing()
    {
        _mollieClient.GetPaymentAsync("tr_unknown", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_unknown", "paid"));

        // Should not throw
        await _sut.HandlePaymentAsync("tr_unknown");

        await _eventDispatcher.DidNotReceive().DispatchAsync(
            Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandlePaymentAsync_WithChargeback_DispatchesChargebackEvent()
    {
        // Use status "open" so the idempotency check doesn't skip processing
        // when Mollie reports "paid" with a chargeback amount.
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_cb",
            Status = "open",
            Amount = 10.00m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        var response = MockPaymentResponse("tr_cb", "paid");
        response.AmountChargedBack = new Mollie.Api.Models.Amount(Mollie.Api.Models.Currency.EUR, 5.00m);
        _mollieClient.GetPaymentAsync("tr_cb", Arg.Any<CancellationToken>()).Returns(response);

        await _sut.HandlePaymentAsync("tr_cb");

        await _eventDispatcher.Received(1).DispatchAsync(
            Arg.Any<ChargebackReceived<string>>(), Arg.Any<CancellationToken>());

        var updated = await _db.Payments.FindAsync(localPayment.Id);
        Assert.Equal(5.00m, updated!.AmountChargedBack);
    }

    [Fact]
    public async Task HandlePaymentAsync_ChargebackOnAPaidPayment_DoesNotReportItPaidAgain()
    {
        // The usual order: the payment was paid (and OrderPaymentPaid dispatched) days ago, then a
        // chargeback arrives. Mollie keeps the status "paid"; only the chargeback is new.
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_cb_paid",
            Status = "paid",
            Amount = 10.00m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        var response = MockPaymentResponse("tr_cb_paid", "paid");
        response.AmountChargedBack = new Mollie.Api.Models.Amount(Mollie.Api.Models.Currency.EUR, 10.00m);
        _mollieClient.GetPaymentAsync("tr_cb_paid", Arg.Any<CancellationToken>()).Returns(response);

        await _sut.HandlePaymentAsync("tr_cb_paid");

        await _eventDispatcher.Received(1).DispatchAsync(
            Arg.Any<ChargebackReceived<string>>(), Arg.Any<CancellationToken>());
        await _eventDispatcher.DidNotReceive().DispatchAsync(
            Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandlePaymentAsync_WithChargeback_NoNewChargeback_DoesNotDispatch()
    {
        // Payment already has 5.00 charged back, Mollie reports same amount
        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_cb_same",
            Status = "paid",
            Amount = 10.00m,
            AmountChargedBack = 5.00m,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        var response = MockPaymentResponse("tr_cb_same", "paid");
        response.AmountChargedBack = new Mollie.Api.Models.Amount(Mollie.Api.Models.Currency.EUR, 5.00m);
        _mollieClient.GetPaymentAsync("tr_cb_same", Arg.Any<CancellationToken>()).Returns(response);

        await _sut.HandlePaymentAsync("tr_cb_same");

        await _eventDispatcher.DidNotReceive().DispatchAsync(
            Arg.Any<ChargebackReceived<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandlePaymentAsync_PaidPayment_DispatchesFirstPaymentPaid_WhenPending()
    {
        var sub = new Subscription<string>
        {
            OwnerId = "user-1",
            Name = "default",
            Plan = "pro",
            Status = SubscriptionStatus.Pending,
        };
        _db.Subscriptions.Add(sub);
        await _db.SaveChangesAsync();

        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_first",
            Status = "open",
            Amount = 0.01m,
            SubscriptionId = sub.Id,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_first", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_first", "paid", "mdt_test"));

        await _sut.HandlePaymentAsync("tr_first");

        await _eventDispatcher.Received(1).DispatchAsync(
            Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HandlePaymentAsync_FailedPayment_DispatchesFirstPaymentFailed_WhenPending()
    {
        var sub = new Subscription<string>
        {
            OwnerId = "user-1",
            Name = "default",
            Plan = "pro",
            Status = SubscriptionStatus.Pending,
        };
        _db.Subscriptions.Add(sub);
        await _db.SaveChangesAsync();

        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_fail_first",
            Status = "open",
            Amount = 0.01m,
            SubscriptionId = sub.Id,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_fail_first", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_fail_first", "failed"));

        await _sut.HandlePaymentAsync("tr_fail_first");

        await _eventDispatcher.Received(1).DispatchAsync(
            Arg.Any<FirstPaymentFailed<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task HandlePaymentAsync_FirstPaymentNotPaid_EndsThePendingSubscription(string status)
    {
        var sub = new Subscription<string>
        {
            OwnerId = "user-1",
            Name = "default",
            Plan = "pro",
            Status = SubscriptionStatus.Pending,
        };
        _db.Subscriptions.Add(sub);
        await _db.SaveChangesAsync();
        _db.Payments.Add(new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_abandoned",
            Status = "open",
            Amount = 11.90m,
            AmountNet = 10m,
            TaxRatePercent = 19m,
            SubscriptionId = sub.Id,
        });
        await _db.SaveChangesAsync();
        _mollieClient.GetPaymentAsync("tr_abandoned", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_abandoned", status));

        await _sut.HandlePaymentAsync("tr_abandoned");

        _db.ChangeTracker.Clear();
        var stored = await _db.Subscriptions.SingleAsync();
        Assert.Equal(SubscriptionStatus.Cancelled, stored.Status);
        Assert.True(stored.IsEnded());
        Assert.Null((await _db.Payments.SingleAsync()).AmountNet);
    }

    [Fact]
    public async Task HandlePaymentAsync_PaidPayment_DoesNotDispatchFirstPaymentPaid_WhenAlreadyActive()
    {
        var sub = new Subscription<string>
        {
            OwnerId = "user-1",
            Name = "default",
            Plan = "pro",
            Status = SubscriptionStatus.Active,
        };
        _db.Subscriptions.Add(sub);
        await _db.SaveChangesAsync();

        var localPayment = new Payment<string>
        {
            OwnerId = "user-1",
            MolliePaymentId = "tr_active",
            Status = "open",
            Amount = 9.99m,
            SubscriptionId = sub.Id,
        };
        _db.Payments.Add(localPayment);
        await _db.SaveChangesAsync();

        _mollieClient.GetPaymentAsync("tr_active", Arg.Any<CancellationToken>())
            .Returns(MockPaymentResponse("tr_active", "paid"));

        await _sut.HandlePaymentAsync("tr_active");

        await _eventDispatcher.DidNotReceive().DispatchAsync(
            Arg.Any<FirstPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    public void Dispose() => _db.Dispose();
}
