using System.Reflection;
using CashierMollie.Extensions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CashierMollie.Tests.Architecture;

/// <summary>Public members that nothing in the library uses must tell the consumer so.</summary>
public class DeadApiSurfaceTests
{
    private static readonly Assembly Library = typeof(CashierMollieOptions).Assembly;

    [Theory]
    [InlineData("BalanceTurnedStale")]
    [InlineData("MandateUpdated")]
    [InlineData("OrderInvoiceAvailable")]
    [InlineData("OrderPaymentFailedDueToInvalidMandate")]
    [InlineData("RefundFailed")]
    [InlineData("RefundProcessed")]
    public void EventThatIsNeverRaised_IsObsoleteAndSaysSo(string name)
    {
        Type type = Library.GetType($"CashierMollie.Events.{name}`1", throwOnError: true)!;

        Assert.StartsWith("Never raised", type.GetCustomAttribute<ObsoleteAttribute>()?.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LocaleOption_IsObsoleteAndSaysSo()
    {
        PropertyInfo property = typeof(CashierMollieOptions).GetProperty("Locale")!;

        Assert.StartsWith("Never read", property.GetCustomAttribute<ObsoleteAttribute>()?.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CashierMollie.Interfaces.IInvoiceGenerator`1")]
    [InlineData("CashierMollie.Services.NullInvoiceGenerator`1")]
    public void InvoiceHook_IsObsoleteAndSaysSo(string name)
    {
        Type type = Library.GetType(name, throwOnError: true)!;

        Assert.StartsWith("Never called", type.GetCustomAttribute<ObsoleteAttribute>()?.Message, StringComparison.Ordinal);
    }

#pragma warning disable CS0618 // The obsolete invoice hook is what these tests are about.
    private sealed class OwnInvoiceGenerator : IInvoiceGenerator<string>
    {
        public Task GenerateAsync(Order<string> order, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    [InlineData("factory")]
    public async Task Startup_WithAnOwnInvoiceGenerator_FailsAndNamesClassAndRemedy(string registration)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => StartHostedServices(services =>
        {
            if (registration == "before")
                services.AddScoped<IInvoiceGenerator<string>, OwnInvoiceGenerator>();
        }, services =>
        {
            if (registration == "after")
                services.AddScoped<IInvoiceGenerator<string>, OwnInvoiceGenerator>();
            if (registration == "factory")
                services.AddScoped<IInvoiceGenerator<string>>(_ => new OwnInvoiceGenerator());
        }));

        Assert.Contains(nameof(OwnInvoiceGenerator), error.Message, StringComparison.Ordinal);
        Assert.Contains("Remove the registration", error.Message, StringComparison.Ordinal);
        Assert.Contains("OrderPaymentPaid", error.Message, StringComparison.Ordinal);
    }
#pragma warning restore CS0618

    [Fact]
    public Task Startup_WithTheShippedInvoiceGenerator_Succeeds() => StartHostedServices(_ => { }, _ => { });

    private static async Task StartHostedServices(Action<IServiceCollection> before, Action<IServiceCollection> after)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        before(services);
        services.AddCashierMollie<string>(new ConfigurationBuilder().Build());
        after(services);

        await using ServiceProvider provider = services.BuildServiceProvider();
        // Only the startup checks: the billing background service needs a database.
        foreach (IHostedService hosted in provider.GetServices<IHostedService>()
                     .Where(h => h.GetType().Assembly == Library && h is not CashierBackgroundService<string>))
        {
            await hosted.StartAsync(CancellationToken.None);
        }
    }
}
