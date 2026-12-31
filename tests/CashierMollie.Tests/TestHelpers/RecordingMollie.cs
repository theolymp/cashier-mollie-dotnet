using System.Net;
using System.Text;
using CashierMollie.Services;
using Mollie.Api.Client;

namespace CashierMollie.Tests.TestHelpers;

/// <summary>One request as it left Mollie.Api: what Mollie would have received.</summary>
public sealed record SentRequest(string Method, string PathAndQuery, string? IdempotencyKey, string? Body);

/// <summary>
/// The library's <see cref="MollieClientService"/> over the real Mollie.Api clients, with only the
/// network replaced. Nothing here names a Mollie.Api model type, so the same tests describe the wire
/// before and after a Mollie.Api major version.
/// </summary>
public sealed class RecordingMollie : HttpMessageHandler
{
    private readonly Queue<(HttpStatusCode Status, string Body)> _answers = new();

    public RecordingMollie()
    {
        var http = new HttpClient(this);
        const string key = "test_0000000000000000000000000000";
        Service = new MollieClientService(
            new CustomerClient(key, http), new PaymentClient(key, http), new SubscriptionClient(key, http),
            new MandateClient(key, http), new RefundClient(key, http));
    }

    public MollieClientService Service { get; }

    public List<SentRequest> Sent { get; } = [];

    public RecordingMollie Answer(string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        _answers.Enqueue((status, body));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Sent.Add(new SentRequest(
            request.Method.Method,
            request.RequestUri!.PathAndQuery,
            request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null,
            request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken)));

        var (status, body) = _answers.Dequeue();
        return new HttpResponseMessage(status)
        {
            RequestMessage = request,
            Content = new StringContent(body, Encoding.UTF8, "application/hal+json"),
        };
    }

    // Response bodies in the shape of Mollie's API reference.

    public static string Payment(string id = "tr_1", string amount = "10.00", string currency = "EUR",
        string createdAt = "2026-03-01T12:00:00+00:00", string metadata = "null") =>
        $$$"""
        {"resource":"payment","id":"{{{id}}}","mode":"test","createdAt":"{{{createdAt}}}","status":"paid",
         "amount":{"value":"{{{amount}}}","currency":"{{{currency}}}"},"amountChargedBack":{"value":"2.50","currency":"{{{currency}}}"},
         "description":"d","method":"creditcard","metadata":{{{metadata}}},"profileId":"pfl_1","sequenceType":"recurring",
         "customerId":"cst_1","_links":{"self":{"href":"https://api.mollie.com/v2/payments/{{{id}}}","type":"application/hal+json"},
         "dashboard":{"href":"https://my.mollie.com/p","type":"text/html"},"documentation":{"href":"https://docs.mollie.com/","type":"text/html"}}
        """ + "}";

    public const string Customer =
        """{"resource":"customer","id":"cst_1","mode":"test","name":"n","email":"e@example.com","createdAt":"2026-03-01T12:00:00+00:00","_links":{}}""";

    public const string Subscription =
        """
        {"resource":"subscription","id":"sub_1","mode":"test","createdAt":"2026-03-01T12:00:00+00:00","status":"active",
         "amount":{"value":"10.00","currency":"EUR"},"interval":"1 month","description":"d","startDate":"2026-04-01",
         "nextPaymentDate":"2026-04-01","mandateId":"mdt_1","customerId":"cst_1","webhookUrl":"https://app.example/hook","_links":{}}
        """;

    public const string Refund =
        """
        {"resource":"refund","id":"re_1","mode":"test","amount":{"value":"3.00","currency":"EUR"},"status":"pending",
         "createdAt":"2026-03-01T12:00:00+00:00","description":"d","paymentId":"tr_1","_links":{}}
        """;

    public const string Mandate =
        """
        {"resource":"mandate","id":"mdt_1","mode":"test","status":"valid","method":"creditcard","customerId":"cst_1",
         "details":{},"signatureDate":"2026-03-01","createdAt":"2026-03-01T12:00:00+00:00","_links":{}}
        """;

    public static string List(string kind, string items, string? next = null) =>
        "{\"count\":1,\"_embedded\":{\"" + kind + "\":[" + items + "]},\"_links\":{\"next\":"
        + (next is null ? "null" : "{\"href\":\"" + next + "\",\"type\":\"application/hal+json\"}") + "}}";

    public static string Error(int status) =>
        "{\"status\":" + status + ",\"title\":\"Refused\",\"detail\":\"because\",\"_links\":{}}";
}
