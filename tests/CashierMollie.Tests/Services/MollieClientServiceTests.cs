using CashierMollie.Tests.TestHelpers;
using CashierMollie.Interfaces;
using CashierMollie.Services;
using Mollie.Api.Client.Abstract;
using Mollie.Api.Models.Customer.Request;
using Mollie.Api.Models.Customer.Response;
using Mollie.Api.Models.Payment;
using Mollie.Api.Models.Payment.Request;
using Mollie.Api.Models.Payment.Response;
using NSubstitute;

namespace CashierMollie.Tests.Services;

public class MollieClientServiceTests
{
    private readonly ICustomerClient _customerClient = Substitute.For<ICustomerClient>();
    private readonly IPaymentClient _paymentClient = Substitute.For<IPaymentClient>();
    private readonly ISubscriptionClient _subscriptionClient = Substitute.For<ISubscriptionClient>();
    private readonly IMandateClient _mandateClient = Substitute.For<IMandateClient>();
    private readonly IRefundClient _refundClient = Substitute.For<IRefundClient>();
    private readonly IMollieClientService _sut;

    public MollieClientServiceTests()
    {
        _sut = new MollieClientService(
            _customerClient, _paymentClient, _subscriptionClient, _mandateClient, _refundClient);
    }

    [Fact]
    public async Task FindCustomerPaymentAsync_ReadsALocalKindCreationTime()
    {
        // A Local DateTime with a zero offset throws in DateTimeOffset's constructor on any host
        // not on UTC; the lookup then failed on every pass and the item was never charged.
        var local = DateTime.SpecifyKind(DateTime.Now.AddMinutes(-5), DateTimeKind.Local);
        var other = Substitute.For<PaymentResponse>();
        other.Id = "tr_other";
        other.CreatedAt = local;
        other.Metadata = """{"cashier_order_item":"6-1"}""";
        var match = Substitute.For<PaymentResponse>();
        match.Id = "tr_match";
        match.CreatedAt = local;
        match.Metadata = """{"cashier_order_item":"7-1","tenant":"acme"}""";
        _customerClient.GetCustomerPaymentListAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(MollieOk.Of(new Mollie.Api.Models.List.Response.ListResponse<PaymentResponse>
            {
                Count = 2, Items = [other, match], Links = null!,
            }));

        var found = await _sut.FindCustomerPaymentAsync("cst_1", "cashier_order_item", "7-1",
            DateTimeOffset.UtcNow.AddDays(-1));
        var none = await _sut.FindCustomerPaymentAsync("cst_1", "cashier_order_item", "8-1",
            DateTimeOffset.UtcNow.AddDays(-1));

        Assert.Equal("tr_match", found?.Id);
        Assert.Null(none);
    }

    [Fact]
    public async Task FindCustomerPaymentAsync_GivesUpWithAnExceptionAfterThePageCap()
    {
        // "Not found" would let the engine charge the item again; past the cap the lookup cannot know.
        var calls = 0;
        _customerClient.GetCustomerPaymentListAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(_ => MollieOk.Of(PageOfRecentPayments($"tr_{++calls}")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.FindCustomerPaymentAsync(
            "cst_1", "cashier_order_item", "7-1", DateTimeOffset.UtcNow.AddDays(-1)));
        Assert.Equal(20, calls);
    }

    [Fact]
    public async Task FindCustomerPaymentAsync_StopsWhenMollieRepeatsAPage()
    {
        var calls = 0;
        _customerClient.GetCustomerPaymentListAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(_ => { calls++; return MollieOk.Of(PageOfRecentPayments("tr_same")); });

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.FindCustomerPaymentAsync(
            "cst_1", "cashier_order_item", "7-1", DateTimeOffset.UtcNow.AddDays(-1)));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task FindCustomerPaymentAsync_StopsWhenTheNextLinkHasNoCursor()
    {
        _customerClient.GetCustomerPaymentListAsync(default!, default, default, default, default, default)
            .ReturnsForAnyArgs(_ => MollieOk.Of(PageOfRecentPayments("")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.FindCustomerPaymentAsync(
            "cst_1", "cashier_order_item", "7-1", DateTimeOffset.UtcNow.AddDays(-1)));
    }

    private static Mollie.Api.Models.List.Response.ListResponse<PaymentResponse> PageOfRecentPayments(string nextFrom)
    {
        var payment = Substitute.For<PaymentResponse>();
        payment.Id = "tr_unrelated";
        payment.CreatedAt = DateTime.UtcNow;
        payment.Metadata = """{"cashier_order_item":"6-1"}""";
        return new Mollie.Api.Models.List.Response.ListResponse<PaymentResponse>
        {
            Count = 1, Items = [payment],
            Links = new Mollie.Api.Models.List.Response.ListResponseLinks<PaymentResponse>
            {
                Self = null!,
                Documentation = null!,
                Next = new Mollie.Api.Models.Url.UrlObjectLink<Mollie.Api.Models.List.Response.ListResponse<PaymentResponse>>
                {
                    Href = $"https://api.mollie.com/v2/customers/cst_1/payments?from={nextFrom}&limit=250",
                    Type = "application/hal+json",
                },
            },
        };
    }

    [Fact]
    public async Task CreateCustomerAsync_DelegatesToClient()
    {
        // Use NSubstitute mock to avoid required member issues
        var expected = Substitute.For<CustomerResponse>();
        expected.Id = "cst_test";
        _customerClient.CreateCustomerAsync(Arg.Any<CustomerRequest>(), Arg.Any<CancellationToken>())
            .Returns(MollieOk.Of(expected));

        var result = await _sut.CreateCustomerAsync("Test User", "test@example.com");

        Assert.Equal("cst_test", result.Id);
    }

    [Fact]
    public async Task CreateFirstPaymentAsync_DelegatesToClient()
    {
        var expected = Substitute.For<PaymentResponse>();
        expected.Id = "tr_test";
        _paymentClient.CreatePaymentAsync(Arg.Any<PaymentRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(MollieOk.Of(expected));

        var result = await _sut.CreateFirstPaymentAsync(
            "cst_test", 9.99m, "EUR", "Test", "https://redirect", "https://webhook");

        Assert.Equal("tr_test", result.Id);
        _ = await _paymentClient.Received(1).CreatePaymentAsync(
            Arg.Is<PaymentRequest>(r => r.SequenceType == SequenceType.First),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateRecurringPaymentAsync_DelegatesToClient()
    {
        var expected = Substitute.For<PaymentResponse>();
        expected.Id = "tr_recurring";
        _paymentClient.CreatePaymentAsync(Arg.Any<PaymentRequest>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(MollieOk.Of(expected));

        var result = await _sut.CreateRecurringPaymentAsync(
            "cst_test", "mdt_test", 9.99m, "EUR", "Test", "https://webhook");

        Assert.Equal("tr_recurring", result.Id);
        _ = await _paymentClient.Received(1).CreatePaymentAsync(
            Arg.Is<PaymentRequest>(r => r.SequenceType == SequenceType.Recurring),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }
}
