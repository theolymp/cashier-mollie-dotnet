using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using CashierMollie.Interfaces;
using CashierMollie.Services;
using Mollie.Api.Client;
using static CashierMollie.Tests.TestHelpers.RecordingMollie;
using RecordingMollie = CashierMollie.Tests.TestHelpers.RecordingMollie;

namespace CashierMollie.Tests.Services;

/// <summary>
/// The requests Mollie receives, field for field, and what the library reads from the answers. These
/// were written against Mollie.Api 4.20.0 and hold unchanged on 5.x: a dependency update that
/// changes a field, a URL, a header or an error turns them red.
/// </summary>
public class MollieWireTests
{
    private const string Hook = "https://app.example/cashier/webhook?tenant=a&x=1";
    private static readonly Dictionary<string, string> Metadata = new() { ["cashier_charge"] = "7", ["note"] = "a \"b\"" };
    private const string MetadataWire = """{"cashier_charge":"7","note":"a \u0022b\u0022"}""";

    // The scope the services put around a create call. Internal on purpose, so it is reached this way.
    private static IDisposable UseKey(string key) => (IDisposable)typeof(MollieClientService).Assembly
        .GetType("CashierMollie.Services.MollieIdempotency", throwOnError: true)!
        .GetMethod("Use", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
        .Invoke(null, [key])!;

    private static void AssertSent(RecordingMollie mollie, string method, string path, string? body)
    {
        var sent = Assert.Single(mollie.Sent);
        Assert.Equal(method, sent.Method);
        Assert.Equal(path, sent.PathAndQuery);
        AssertJson(body, sent.Body);
    }

    // Field order and escaping mean nothing to Mollie; names, values and JSON types do.
    private static void AssertJson(string? expected, string? actual)
    {
        if (expected is null)
            Assert.Null(actual);
        else
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual!)), $"Sent: {actual}");
    }

    [Fact]
    public async Task Customer_CreateGetUpdate()
    {
        var mollie = new RecordingMollie().Answer(Customer);
        Assert.Equal("cst_1", (await mollie.Service.CreateCustomerAsync("Ann", "a@example.com", default)).Id);
        AssertSent(mollie, "POST", "/v2/customers", """{"name":"Ann","email":"a@example.com"}""");

        mollie = new RecordingMollie().Answer(Customer);
        await mollie.Service.GetCustomerAsync("cst_1", default);
        AssertSent(mollie, "GET", "/v2/customers/cst_1", null);

        mollie = new RecordingMollie().Answer(Customer);
        await mollie.Service.UpdateCustomerAsync("cst_1", "Bo", null, default);
        AssertSent(mollie, "POST", "/v2/customers/cst_1", """{"name":"Bo"}""");
    }

    [Fact]
    public async Task FirstPayment_SendsAmountWebhookMetadataAndTheScopedIdempotencyKey()
    {
        var mollie = new RecordingMollie().Answer(Payment());
        using (UseKey("key-first"))
            await mollie.Service.CreateFirstPaymentAsync("cst_1", 8.4915m, "EUR", "d", "https://app.example/back", Hook, Metadata, default);

        AssertSent(mollie, "POST", "/v2/payments",
            """{"amount":{"currency":"EUR","value":"8.49"},"description":"d","redirectUrl":"https://app.example/back","webhookUrl":"https://app.example/cashier/webhook?tenant=a\u0026x=1","customerId":"cst_1","sequenceType":"first","metadata":""" + MetadataWire + "}");
        Assert.Equal("key-first", mollie.Sent[0].IdempotencyKey);
    }

    [Fact]
    public async Task RecurringPayment_SendsMandateAndTheScopedIdempotencyKey()
    {
        var mollie = new RecordingMollie().Answer(Payment()).Answer(Payment());
        using (UseKey("key-recurring"))
            await mollie.Service.CreateRecurringPaymentAsync("cst_1", "mdt_1", 10.005m, "EUR", "d", Hook, null, default);
        await mollie.Service.CreateRecurringPaymentAsync("cst_1", "mdt_1", 10m, "EUR", "d", Hook, null, default);

        AssertJson("""{"amount":{"currency":"EUR","value":"10.01"},"description":"d","webhookUrl":"https://app.example/cashier/webhook?tenant=a\u0026x=1","customerId":"cst_1","sequenceType":"recurring","mandateId":"mdt_1"}""",
            mollie.Sent[0].Body);
        Assert.Equal("key-recurring", mollie.Sent[0].IdempotencyKey);
        // Outside the scope Mollie.Api sends a random key of its own, never the previous one.
        Assert.True(Guid.TryParse(mollie.Sent[1].IdempotencyKey, out _));
    }

    [Fact]
    public async Task Subscription_CreateSendsStartDateAsTheUtcCalendarDate()
    {
        var mollie = new RecordingMollie().Answer(Subscription);
        var result = await mollie.Service.CreateSubscriptionAsync("cst_1", 9.999m, "EUR", "1 month", "d", Hook, "mdt_1", Metadata,
            new DateTimeOffset(2026, 4, 1, 1, 30, 0, TimeSpan.FromHours(2)), default);

        Assert.Equal("sub_1", result.Id);
        AssertSent(mollie, "POST", "/v2/customers/cst_1/subscriptions",
            """{"amount":{"currency":"EUR","value":"10.00"},"interval":"1 month","startDate":"2026-03-31","description":"d","mandateId":"mdt_1","webhookUrl":"https://app.example/cashier/webhook?tenant=a\u0026x=1","metadata":""" + MetadataWire + "}");
    }

    [Fact]
    public async Task Subscription_WithoutStartDateSendsNone()
    {
        var mollie = new RecordingMollie().Answer(Subscription);
        await mollie.Service.CreateSubscriptionAsync("cst_1", 5m, "EUR", "1 month", "d", Hook, null, null, null, default);

        Assert.DoesNotContain("startDate", mollie.Sent[0].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Subscription_GetUpdateMandateCancel()
    {
        var mollie = new RecordingMollie().Answer(Subscription);
        await mollie.Service.GetSubscriptionAsync("cst_1", "sub_1", default);
        AssertSent(mollie, "GET", "/v2/customers/cst_1/subscriptions/sub_1", null);

        mollie = new RecordingMollie().Answer(Subscription);
        await mollie.Service.UpdateSubscriptionAsync("cst_1", "sub_1", 12.345m, null, "new", default);
        AssertSent(mollie, "PATCH", "/v2/customers/cst_1/subscriptions/sub_1",
            """{"amount":{"currency":"EUR","value":"12.35"},"description":"new"}""");

        mollie = new RecordingMollie().Answer(Subscription);
        await mollie.Service.UpdateSubscriptionMandateAsync("cst_1", "sub_1", "mdt_2", default);
        AssertSent(mollie, "PATCH", "/v2/customers/cst_1/subscriptions/sub_1", """{"mandateId":"mdt_2"}""");

        mollie = new RecordingMollie().Answer(Subscription);
        await mollie.Service.CancelSubscriptionAsync("cst_1", "sub_1", default);
        AssertSent(mollie, "DELETE", "/v2/customers/cst_1/subscriptions/sub_1", null);
    }

    [Fact]
    public async Task Mandate_GetListRevoke()
    {
        var mollie = new RecordingMollie().Answer(Mandate);
        Assert.Equal("valid", (await mollie.Service.GetMandateAsync("cst_1", "mdt_1", default)).Status);
        AssertSent(mollie, "GET", "/v2/customers/cst_1/mandates/mdt_1", null);

        mollie = new RecordingMollie().Answer(List("mandates", Mandate));
        Assert.Equal("mdt_1", Assert.Single((await mollie.Service.GetMandateListAsync("cst_1", default)).Items).Id);
        AssertSent(mollie, "GET", "/v2/customers/cst_1/mandates", null);

        mollie = new RecordingMollie().Answer("", HttpStatusCode.NoContent);
        await mollie.Service.RevokeMandateAsync("cst_1", "mdt_1", default);
        AssertSent(mollie, "DELETE", "/v2/customers/cst_1/mandates/mdt_1", null);
    }

    [Fact]
    public async Task Refund_CreateAndGet()
    {
        var mollie = new RecordingMollie().Answer(Refund);
        Assert.Equal("re_1", (await mollie.Service.CreateRefundAsync("tr_1", 3.005m, "EUR", "why", null, default)).Id);
        AssertSent(mollie, "POST", "/v2/payments/tr_1/refunds", """{"amount":{"currency":"EUR","value":"3.01"},"description":"why"}""");

        mollie = new RecordingMollie().Answer(Refund);
        await mollie.Service.GetRefundAsync("tr_1", "re_1", default);
        AssertSent(mollie, "GET", "/v2/payments/tr_1/refunds/re_1", null);
    }

    [Fact]
    public async Task ListRefunds_FollowsTheCursor()
    {
        var mollie = new RecordingMollie()
            .Answer(List("refunds", Refund, "https://api.mollie.com/v2/payments/tr_1/refunds?from=re_next&limit=250"))
            .Answer(List("refunds", Refund));

        var refunds = await mollie.Service.ListRefundsAsync("tr_1", default);

        Assert.Equal(2, refunds.Count);
        Assert.Equal(["/v2/payments/tr_1/refunds?limit=250", "/v2/payments/tr_1/refunds?from=re_next&limit=250"],
            mollie.Sent.Select(s => s.PathAndQuery));
    }

    // The chargeback idempotency key prints the amount as it was read, so a lost scale would key the
    // same chargeback anew after an upgrade.
    [Theory]
    [InlineData("EUR", "10.00")]
    [InlineData("EUR", "10.50")]
    [InlineData("JPY", "1000")]
    public async Task AnAmountFromMollieKeepsItsScale(string currency, string value)
    {
        var mollie = new RecordingMollie().Answer(Payment(amount: value, currency: currency));

        var payment = await mollie.Service.GetPaymentAsync("tr_1", default);

        Assert.Equal(value, payment.Amount.Value.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task FindCustomerPayment_FollowsTheCursorAndComparesInstants()
    {
        var since = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var mollie = new RecordingMollie()
            .Answer(List("payments", Payment("tr_other"), "https://api.mollie.com/v2/customers/cst_1/payments?from=tr_next&limit=250"))
            // 13:00+01:00 is exactly the bound, so it is still inside the window.
            .Answer(List("payments", Payment("tr_hit", createdAt: "2026-03-01T13:00:00+01:00", metadata: """{"cashier_charge":"7"}""")));

        var found = await mollie.Service.FindCustomerPaymentAsync("cst_1", "cashier_charge", "7", since, default);

        Assert.Equal("tr_hit", found!.Id);
        Assert.Equal(["/v2/customers/cst_1/payments?limit=250", "/v2/customers/cst_1/payments?from=tr_next&limit=250"],
            mollie.Sent.Select(s => s.PathAndQuery));
    }

    [Fact]
    public async Task FindCustomerPayment_StopsAtTheFirstOlderPayment()
    {
        var mollie = new RecordingMollie().Answer(List("payments",
            Payment("tr_old", createdAt: "2026-03-01T11:59:59+00:00", metadata: """{"cashier_charge":"7"}""")));

        Assert.Null(await mollie.Service.FindCustomerPaymentAsync("cst_1", "cashier_charge", "7",
            new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero), default));
    }

    // A call that Mollie refuses has to throw, with Mollie's status: the engines decide from it
    // whether a charge was refused, is still running or may be repeated. A client that only
    // returned the failure would let every one of these pass as done.
    public static TheoryData<string, int> EveryCallTimesStatus()
    {
        var data = new TheoryData<string, int>();
        foreach (var call in Calls.Keys)
        {
            foreach (var status in (int[])[401, 404, 409, 422, 429, 500])
                data.Add(call, status);
        }

        return data;
    }

    private static readonly Dictionary<string, Func<MollieClientService, Task>> Calls = new()
    {
        [nameof(MollieClientService.CreateCustomerAsync)] = s => s.CreateCustomerAsync("n", null, default),
        [nameof(MollieClientService.GetCustomerAsync)] = s => s.GetCustomerAsync("cst_1", default),
        [nameof(MollieClientService.UpdateCustomerAsync)] = s => s.UpdateCustomerAsync("cst_1", "n", null, default),
        [nameof(MollieClientService.CreateFirstPaymentAsync)] = s => s.CreateFirstPaymentAsync("cst_1", 1m, "EUR", "d", Hook, Hook, null, default),
        [nameof(MollieClientService.CreateRecurringPaymentAsync)] = s => s.CreateRecurringPaymentAsync("cst_1", "mdt_1", 1m, "EUR", "d", Hook, null, default),
        [nameof(MollieClientService.GetPaymentAsync)] = s => s.GetPaymentAsync("tr_1", default),
        [nameof(MollieClientService.FindCustomerPaymentAsync)] = s => s.FindCustomerPaymentAsync("cst_1", "k", "v", DateTimeOffset.MinValue, default),
        [nameof(MollieClientService.CreateSubscriptionAsync)] = s => s.CreateSubscriptionAsync("cst_1", 1m, "EUR", "1 month", "d", Hook, null, null, null, default),
        [nameof(MollieClientService.GetSubscriptionAsync)] = s => s.GetSubscriptionAsync("cst_1", "sub_1", default),
        [nameof(MollieClientService.CancelSubscriptionAsync)] = s => s.CancelSubscriptionAsync("cst_1", "sub_1", default),
        [nameof(MollieClientService.UpdateSubscriptionAsync)] = s => s.UpdateSubscriptionAsync("cst_1", "sub_1", 1m, null, null, default),
        [nameof(MollieClientService.UpdateSubscriptionMandateAsync)] = s => s.UpdateSubscriptionMandateAsync("cst_1", "sub_1", "mdt_1", default),
        [nameof(MollieClientService.GetMandateAsync)] = s => s.GetMandateAsync("cst_1", "mdt_1", default),
        [nameof(MollieClientService.GetMandateListAsync)] = s => s.GetMandateListAsync("cst_1", default),
        [nameof(MollieClientService.RevokeMandateAsync)] = s => s.RevokeMandateAsync("cst_1", "mdt_1", default),
        [nameof(MollieClientService.CreateRefundAsync)] = s => s.CreateRefundAsync("tr_1", 1m, "EUR", null, null, default),
        [nameof(MollieClientService.GetRefundAsync)] = s => s.GetRefundAsync("tr_1", "re_1", default),
        [nameof(MollieClientService.ListRefundsAsync)] = s => s.ListRefundsAsync("tr_1", default),
    };

    // A new facade method without an entry above would go out untested.
    [Fact]
    public void EveryMethodOfTheFacadeAnswersAnError() =>
        Assert.Equal(typeof(IMollieClientService).GetMethods().Select(m => m.Name).Order(StringComparer.Ordinal),
            Calls.Keys.Order(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(EveryCallTimesStatus))]
    public async Task AnErrorAnswerThrowsWithMolliesStatus(string call, int status)
    {
        var mollie = new RecordingMollie().Answer(Error(status), (HttpStatusCode)status);

        var ex = await Assert.ThrowsAsync<MollieApiException>(() => Calls[call](mollie.Service));

        Assert.Equal(status, ex.Details.Status);
        Assert.Equal("because", ex.Details.Detail);
    }

    [Fact]
    public async Task AnErrorAnswerThatIsNotJsonStillThrowsWithTheHttpStatus()
    {
        var mollie = new RecordingMollie().Answer("<html>bad gateway</html>", HttpStatusCode.BadGateway);

        var ex = await Assert.ThrowsAsync<MollieApiException>(() => mollie.Service.GetPaymentAsync("tr_1", default));

        Assert.Equal(502, ex.Details.Status);
    }
}
