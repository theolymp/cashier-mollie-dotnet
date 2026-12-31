using CashierMollie.Interfaces;
using CashierMollie.Models;
using Mollie.Api.Client.Abstract;
using Mollie.Api.Models;
using Mollie.Api.Models.Customer.Request;
using Mollie.Api.Models.Customer.Response;
using Mollie.Api.Models.List.Response;
using Mollie.Api.Models.Mandate.Response;
using Mollie.Api.Models.Payment;
using Mollie.Api.Models.Payment.Request;
using Mollie.Api.Models.Payment.Response;
using Mollie.Api.Models.Refund.Request;
using Mollie.Api.Models.Refund.Response;
using Mollie.Api.Models.Subscription.Request;
using Mollie.Api.Models.Subscription.Response;

namespace CashierMollie.Services;

public class MollieClientService : IMollieClientService
{
    private readonly ICustomerClient _customerClient;
    private readonly IPaymentClient _paymentClient;
    private readonly ISubscriptionClient _subscriptionClient;
    private readonly IMandateClient _mandateClient;
    private readonly IRefundClient _refundClient;

    public MollieClientService(
        ICustomerClient customerClient,
        IPaymentClient paymentClient,
        ISubscriptionClient subscriptionClient,
        IMandateClient mandateClient,
        IRefundClient refundClient)
    {
        _customerClient = customerClient;
        _paymentClient = paymentClient;
        _subscriptionClient = subscriptionClient;
        _mandateClient = mandateClient;
        _refundClient = refundClient;
    }

    public async Task<CustomerResponse> CreateCustomerAsync(string name, string? email, CancellationToken ct)
    {
        var request = new CustomerRequest { Name = name, Email = email };
        return (await _customerClient.CreateCustomerAsync(request, ct)).EnsureSuccess();
    }

    public async Task<CustomerResponse> GetCustomerAsync(string customerId, CancellationToken ct)
        => (await _customerClient.GetCustomerAsync(customerId, testmode: false, cancellationToken: ct)).EnsureSuccess();

    public async Task<CustomerResponse> UpdateCustomerAsync(string customerId, string? name, string? email, CancellationToken ct)
    {
        var request = new CustomerRequest { Name = name, Email = email };
        return (await _customerClient.UpdateCustomerAsync(customerId, request, cancellationToken: ct)).EnsureSuccess();
    }

    public async Task<PaymentResponse> CreateFirstPaymentAsync(string customerId, decimal amount,
        string currency, string description, string redirectUrl, string webhookUrl,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct)
    {
        var request = new PaymentRequest
        {
            Amount = ToMollie(currency, amount),
            Description = description,
            RedirectUrl = redirectUrl,
            WebhookUrl = webhookUrl,
            CustomerId = customerId,
            SequenceType = SequenceType.First,
            Metadata = MetadataJson.Serialise(metadata),
        };
        if (MollieIdempotency.Current is not { } key)
            return (await _paymentClient.CreatePaymentAsync(request, cancellationToken: ct)).EnsureSuccess();

        using (_paymentClient.WithIdempotencyKey(key))
            return (await _paymentClient.CreatePaymentAsync(request, cancellationToken: ct)).EnsureSuccess();
    }

    public async Task<PaymentResponse> CreateRecurringPaymentAsync(string customerId, string mandateId,
        decimal amount, string currency, string description, string webhookUrl,
        IReadOnlyDictionary<string, string>? metadata, CancellationToken ct)
    {
        var request = new PaymentRequest
        {
            Amount = ToMollie(currency, amount),
            Description = description,
            WebhookUrl = webhookUrl,
            CustomerId = customerId,
            MandateId = mandateId,
            SequenceType = SequenceType.Recurring,
            Metadata = MetadataJson.Serialise(metadata),
        };
        if (MollieIdempotency.Current is not { } key)
            return (await _paymentClient.CreatePaymentAsync(request, cancellationToken: ct)).EnsureSuccess();

        using (_paymentClient.WithIdempotencyKey(key))
            return (await _paymentClient.CreatePaymentAsync(request, cancellationToken: ct)).EnsureSuccess();
    }


    public async Task<PaymentResponse> GetPaymentAsync(string paymentId, CancellationToken ct)
        => (await _paymentClient.GetPaymentAsync(paymentId, cancellationToken: ct)).EnsureSuccess();

    /// <inheritdoc />
    public async Task<PaymentResponse?> FindCustomerPaymentAsync(string customerId, string key, string value,
        DateTimeOffset createdSince, CancellationToken ct = default)
    {
        // Newest first, so paging stops at the first payment older than the bound. A customer with
        // more payments than the cap inside the window gets an exception, not "not found": not found
        // lets the caller charge again.
        string? from = null;
        for (var pageNumber = 0; ; pageNumber++)
        {
            if (pageNumber == MaxLookupPages)
            {
                throw new InvalidOperationException(
                    $"Customer {customerId} has more than {MaxLookupPages * 250} payments since {createdSince:O}; the lookup stopped without an answer.");
            }
            var page = (await _customerClient.GetCustomerPaymentListAsync(customerId, from, 250, cancellationToken: ct)).EnsureSuccess();
            var items = page.Items ?? [];
            foreach (var payment in items)
            {
                // A payment without a creation time says nothing about the bound: read on.
                if (payment.CreatedAt != default && payment.CreatedAt < createdSince)
                    return null;
                if (MetadataJson.TryDeserialise(payment.Metadata, out var metadata)
                    && metadata is not null && metadata.TryGetValue(key, out var found) && found == value)
                {
                    return payment;
                }
            }

            // The next page starts at the payment after this page's last one; Mollie names it in
            // the next link only, so a page without one is the last.
            if (items.Count == 0 || page.Links?.Next is null)
                return null;
            var next = new Uri(page.Links.Next.Href);
            var nextFrom = System.Web.HttpUtility.ParseQueryString(next.Query)["from"];
            if (string.IsNullOrEmpty(nextFrom))
                throw new InvalidOperationException($"Mollie named a next page without a cursor for customer {customerId}; the lookup stopped without an answer.");
            if (nextFrom == from)
                throw new InvalidOperationException($"Mollie returned the same page twice for customer {customerId}; the lookup stopped without an answer.");
            from = nextFrom;
        }
    }

    /// <summary>Pages of 250 that <see cref="FindCustomerPaymentAsync"/> reads before it gives up.</summary>
    internal const int MaxLookupPages = 20;

    public async Task<SubscriptionResponse> CreateSubscriptionAsync(string customerId, decimal amount,
        string currency, string interval, string description, string webhookUrl, string? mandateId,
        IReadOnlyDictionary<string, string>? metadata, DateTimeOffset? startDate, CancellationToken ct)
    {
        var request = new SubscriptionRequest
        {
            StartDate = startDate is { } start ? DateOnly.FromDateTime(start.UtcDateTime) : null,
            Amount = ToMollie(currency, amount),
            Interval = interval,
            Description = description,
            WebhookUrl = webhookUrl,
            MandateId = mandateId,
            Metadata = MetadataJson.Serialise(metadata),
        };
        return (await _subscriptionClient.CreateSubscriptionAsync(customerId, request, ct)).EnsureSuccess();
    }

    public async Task<SubscriptionResponse> GetSubscriptionAsync(string customerId, string subscriptionId, CancellationToken ct)
        => (await _subscriptionClient.GetSubscriptionAsync(customerId, subscriptionId, testmode: false, cancellationToken: ct)).EnsureSuccess();

    public async Task CancelSubscriptionAsync(string customerId, string subscriptionId, CancellationToken ct)
        => (await _subscriptionClient.CancelSubscriptionAsync(customerId, subscriptionId, testmode: false, cancellationToken: ct)).EnsureSuccess();

    public async Task<SubscriptionResponse> UpdateSubscriptionAsync(string customerId, string subscriptionId,
        decimal? amount, string? currency, string? description, CancellationToken ct)
    {
        var request = new SubscriptionUpdateRequest();
        if (amount.HasValue) request.Amount = ToMollie(currency ?? Currency.EUR, amount.Value);
        if (description != null) request.Description = description;
        return (await _subscriptionClient.UpdateSubscriptionAsync(customerId, subscriptionId, request, ct)).EnsureSuccess();
    }

    /// <inheritdoc />
    public async Task<SubscriptionResponse> UpdateSubscriptionMandateAsync(string customerId, string subscriptionId,
        string mandateId, CancellationToken ct)
        => (await _subscriptionClient.UpdateSubscriptionAsync(customerId, subscriptionId,
            new SubscriptionUpdateRequest { MandateId = mandateId }, ct)).EnsureSuccess();

    public async Task<MandateResponse> GetMandateAsync(string customerId, string mandateId, CancellationToken ct)
        => (await _mandateClient.GetMandateAsync(customerId, mandateId, cancellationToken: ct)).EnsureSuccess();

    public async Task<ListResponse<MandateResponse>> GetMandateListAsync(string customerId, CancellationToken ct)
        => (await _mandateClient.GetMandateListAsync(customerId, cancellationToken: ct)).EnsureSuccess();

    public async Task RevokeMandateAsync(string customerId, string mandateId, CancellationToken ct)
        => (await _mandateClient.RevokeMandate(customerId, mandateId, cancellationToken: ct)).EnsureSuccess();

    /// <inheritdoc />
    public async Task<RefundResponse> CreateRefundAsync(string paymentId, decimal amount,
        string currency, string? description, IReadOnlyDictionary<string, string>? metadata, CancellationToken ct)
    {
        var request = new RefundRequest
        {
            Amount = ToMollie(currency, amount),
            Description = description,
            Metadata = MetadataJson.Serialise(metadata),
        };
        if (MollieIdempotency.Current is not { } key)
            return (await _refundClient.CreatePaymentRefundAsync(paymentId, request, cancellationToken: ct)).EnsureSuccess();

        using (_refundClient.WithIdempotencyKey(key))
            return (await _refundClient.CreatePaymentRefundAsync(paymentId, request, cancellationToken: ct)).EnsureSuccess();
    }

    /// <inheritdoc />
    public async Task<List<RefundResponse>> ListRefundsAsync(string paymentId, CancellationToken ct)
    {
        var refunds = new List<RefundResponse>();
        string? from = null;
        for (var pageNumber = 0; pageNumber < MaxLookupPages; pageNumber++)
        {
            var page = (await _refundClient.GetPaymentRefundListAsync(paymentId, from, 250, cancellationToken: ct))
                .EnsureSuccess();
            var items = page.Items ?? [];
            refunds.AddRange(items);
            if (items.Count == 0 || page.Links?.Next is null)
                return refunds;
            var next = new Uri(page.Links.Next.Href);
            var nextFrom = System.Web.HttpUtility.ParseQueryString(next.Query)["from"];
            if (string.IsNullOrEmpty(nextFrom) || nextFrom == from)
                break;
            from = nextFrom;
        }

        // A partial list would read as "not refunded" and pay again.
        throw new InvalidOperationException($"The refunds of payment {paymentId} could not be listed completely.");
    }

    /// <inheritdoc />
    public async Task<RefundResponse> GetRefundAsync(string paymentId, string refundId,
        CancellationToken ct)
    {
        return (await _refundClient.GetPaymentRefundAsync(paymentId, refundId, cancellationToken: ct)).EnsureSuccess();
    }

    // Mollie.Api 5 sends an amount as it is given, so it is rounded here.
    private static Amount ToMollie(string currency, decimal value) =>
        new(currency, Money.ToWire(currency, value));
}
