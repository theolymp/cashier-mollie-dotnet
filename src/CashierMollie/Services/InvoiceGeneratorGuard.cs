using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CashierMollie.Services;

/// <summary>
/// Stops the application at startup when the consumer registered an invoice generator of their own.
/// Nothing calls it, so it would otherwise look like a working invoice integration.
/// </summary>
internal sealed class InvoiceGeneratorGuard<TKey>(IServiceScopeFactory scopes) : IHostedService
    where TKey : IEquatable<TKey>
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
#pragma warning disable CS0618 // Looking for registrations of the obsolete hook is the point.
        foreach (var generator in scope.ServiceProvider.GetServices<Interfaces.IInvoiceGenerator<TKey>>())
        {
            if (generator.GetType() == typeof(NullInvoiceGenerator<TKey>))
                continue;

            throw new InvalidOperationException(
                $"'{generator.GetType().FullName}' is registered as IInvoiceGenerator, but CashierMollie never calls it, "
                    + "so no invoice would be created. Remove the registration and create invoices in your own "
                    + "OrderPaymentPaid<TKey> handler.");
        }
#pragma warning restore CS0618
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
