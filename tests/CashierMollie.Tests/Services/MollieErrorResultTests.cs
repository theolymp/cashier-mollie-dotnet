using System.Reflection;
using CashierMollie.Interfaces;
using CashierMollie.Services;
using Mollie.Api.Client;
using Mollie.Api.Client.Abstract;
using Mollie.Api.Models;
using Mollie.Api.Models.Error;
using NSubstitute;

namespace CashierMollie.Tests.Services;

/// <summary>
/// An error from Mollie must reach the caller as an exception.
/// </summary>
/// <remarks>
/// Up to Mollie.Api 4 the client threw by itself. Since Mollie.Api 5 it returns a
/// <see cref="MollieResult{T}"/> with <c>Success = false</c> and never throws; only the
/// <c>EnsureSuccess()</c> in <see cref="MollieClientService"/> turns it back into an exception.
/// A call without it would hand the engine a <c>null</c> payment, or for a cancel or revoke
/// nothing at all, and the engine would record a charge or a cancellation Mollie refused.
/// Every Mollie.Api client call returning a result answers with a refusal here.
/// </remarks>
public class MollieErrorResultTests
{
    public static TheoryData<string> Calls() => new(Cases.Keys);

    private static readonly Dictionary<string, Func<IMollieClientService, Task>> Cases = new()
    {
        ["CreateCustomerAsync"] = s => s.CreateCustomerAsync("n", "e@example.com"),
        ["GetCustomerAsync"] = s => s.GetCustomerAsync("cst_1"),
        ["UpdateCustomerAsync"] = s => s.UpdateCustomerAsync("cst_1", "n", null),
        ["CreateFirstPaymentAsync"] = s => s.CreateFirstPaymentAsync("cst_1", 1m, "EUR", "d", "https://r", "https://w"),
        ["CreateRecurringPaymentAsync"] = s => s.CreateRecurringPaymentAsync("cst_1", "mdt_1", 1m, "EUR", "d", "https://w"),
        ["GetPaymentAsync"] = s => s.GetPaymentAsync("tr_1"),
        ["CreateSubscriptionAsync"] = s => s.CreateSubscriptionAsync("cst_1", 1m, "EUR", "1 month", "d", "https://w"),
        ["GetSubscriptionAsync"] = s => s.GetSubscriptionAsync("cst_1", "sub_1"),
        ["CancelSubscriptionAsync"] = s => s.CancelSubscriptionAsync("cst_1", "sub_1"),
        ["UpdateSubscriptionAsync"] = s => s.UpdateSubscriptionAsync("cst_1", "sub_1", 2m, "EUR", null),
        ["UpdateSubscriptionMandateAsync"] = s => s.UpdateSubscriptionMandateAsync("cst_1", "sub_1", "mdt_1"),
        ["GetMandateAsync"] = s => s.GetMandateAsync("cst_1", "mdt_1"),
        ["GetMandateListAsync"] = s => s.GetMandateListAsync("cst_1"),
        ["RevokeMandateAsync"] = s => s.RevokeMandateAsync("cst_1", "mdt_1"),
        ["CreateRefundAsync"] = s => s.CreateRefundAsync("tr_1", 1m, "EUR", null),
        ["GetRefundAsync"] = s => s.GetRefundAsync("tr_1", "re_1"),
        ["FindCustomerPaymentAsync"] = s => s.FindCustomerPaymentAsync("cst_1", "k", "v", DateTimeOffset.UtcNow.AddDays(-1)),
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task ARefusalFromMollieThrows(string call)
    {
        var customers = Refusing<ICustomerClient>();
        var payments = Refusing<IPaymentClient>();
        var subscriptions = Refusing<ISubscriptionClient>();
        var mandates = Refusing<IMandateClient>();
        var refunds = Refusing<IRefundClient>();
        IMollieClientService sut = new MollieClientService(customers, payments, subscriptions, mandates, refunds);

        var thrown = await Assert.ThrowsAsync<MollieApiException>(() => Cases[call](sut));

        Assert.Equal(422, thrown.Details.Status);
    }

    /// <summary>
    /// A failure without a JSON error body, such as a 503 from a proxy, still carries its status.
    /// The dunning classifier in the managed engine decides retry or refusal by that status alone.
    /// </summary>
    [Fact]
    public void AFailureWithoutAnErrorBodyKeepsItsHttpStatus()
    {
        var failed = new MollieResult<Mollie.Api.Models.Payment.Response.PaymentResponse>
        {
            Success = false,
            HttpStatusCode = System.Net.HttpStatusCode.ServiceUnavailable,
            ResponseBody = "<html>bad gateway</html>",
        };

        var thrown = Assert.Throws<MollieApiException>(() => failed.EnsureSuccess());

        Assert.Equal(503, thrown.Details.Status);
    }

    /// <summary>
    /// Mollie's <c>"10.00"</c> keeps its two places as a decimal. The chargeback idempotency key
    /// prints the amount, so a lost scale would key the same chargeback anew after an upgrade.
    /// </summary>
    [Theory]
    [InlineData("EUR", "10.00")]
    [InlineData("EUR", "10.50")]
    [InlineData("JPY", "1000")]
    public void AnAmountFromMollieKeepsItsScale(string currency, string value)
    {
        var amount = System.Text.Json.JsonSerializer.Deserialize<Amount>(
            $$"""{"currency":"{{currency}}","value":"{{value}}"}""")!;

        Assert.Equal(value, amount.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void EveryMethodOfTheFacadeIsCovered()
    {
        string[] methods = typeof(IMollieClientService).GetMethods().Select(m => m.Name).Order().ToArray();

        Assert.Equal(methods, Cases.Keys.Order().ToArray());
    }

    /// <summary>A substitute whose every call returning a Mollie result answers with a 422.</summary>
    private static T Refusing<T>() where T : class
    {
        T client = Substitute.For<T>();
        foreach (MethodInfo method in typeof(T).GetMethods())
        {
            if (method.IsGenericMethodDefinition || !method.ReturnType.IsGenericType
                || method.ReturnType.GetGenericTypeDefinition() != typeof(Task<>))
            {
                continue;
            }
            Type result = method.ReturnType.GetGenericArguments()[0];
            if (!typeof(MollieResult).IsAssignableFrom(result)
                && !(result.IsGenericType && result.GetGenericTypeDefinition() == typeof(MollieResult<>)))
            {
                continue;
            }

            object refusal = Activator.CreateInstance(result)!;
            result.GetProperty("Success")!.SetValue(refusal, false);
            result.GetProperty("Error")!.SetValue(refusal,
                new MollieErrorMessage { Status = 422, Title = "Unprocessable Entity", Detail = "refused" });
            object task = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(result)
                .Invoke(null, [refusal])!;
            object?[] args = method.GetParameters()
                .Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
                .ToArray();
            object? configured = method.Invoke(client, args);
            typeof(MollieErrorResultTests).GetMethod(nameof(Answer), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(result).Invoke(null, [configured, task]);
        }
        return client;
    }

    private static void Answer<TResult>(Task<TResult> call, Task<TResult> refusal) => call.ReturnsForAnyArgs(refusal);
}
