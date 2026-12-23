using CashierMollie.Data;
using CashierMollie.Interfaces;
using CashierMollie.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CashierMollie.Extensions;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers CashierMollie services in the DI container.
    /// Call AddMollieApi() from Mollie.Api separately to register Mollie API clients.
    /// </summary>
    public static IServiceCollection AddCashierMollie<TKey>(
        this IServiceCollection services,
        IConfiguration configuration,
        Action<DbContextOptionsBuilder>? dbContextOptions = null)
        where TKey : IEquatable<TKey>
    {
        services.Configure<CashierMollieOptions>(
            configuration.GetSection(CashierMollieOptions.SectionName));
        // ApiKey is bound into the options object and read by nothing IN THIS LIBRARY: the Mollie
        // client is authenticated by the consumer's own AddMollieApi() call. That is not the same
        // as inert — consumers bind this section and read the key themselves, and at least one
        // uses it to decide whether to call AddCashierMollie at all. Nothing validates it here or
        // at runtime: an earlier comment claimed MollieClientService did, and that file contains
        // no reference to it. Both measured, so neither claim comes back.

        if (dbContextOptions != null)
            services.AddDbContext<CashierDbContext<TKey>>(dbContextOptions);

        // Core services
        services.AddScoped<IMollieClientService, MollieClientService>();
        services.AddScoped<ICashierService<TKey>, CashierService<TKey>>();
        services.AddScoped<IWebhookService, WebhookService<TKey>>();

        // Billing engine (configured via options)
        var opts = configuration.GetSection(CashierMollieOptions.SectionName).Get<CashierMollieOptions>()
            ?? new CashierMollieOptions();
        if (opts.BillingEngine == BillingEngineType.Managed)
        {
            services.AddScoped<IBillingEngine<TKey>, ManagedBillingEngine<TKey>>();
            services.AddHostedService<CashierBackgroundService<TKey>>();
        }
        else
        {
            services.AddScoped<IBillingEngine<TKey>, MollieBillingEngine<TKey>>();
        }

        // Dunning, on both engines. The job is registered always and returns at once unless
        // CashierMollie:Dunning:Enabled is true.
        // The clock of the dunning schedule; register your own TimeProvider to move it in tests.
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<DunningService<TKey>>();
        services.AddHostedService<DunningBackgroundService<TKey>>();

        // The webhook's event outbox: dispatches again what failed. Registered always; returns at
        // once when CashierMollie:Outbox:Enabled is false.
        services.AddScoped<OutboxService<TKey>>();
        services.AddHostedService<OutboxBackgroundService<TKey>>();

        // Startup diagnostics: surfaces the effective billing engine and warns about a webhook URL
        // Mollie cannot call back. Both failure modes are otherwise silent until real payments run.
        services.AddHostedService<CashierStartupDiagnostics>();

        // Feature services
        services.AddScoped<ICouponService<TKey>, CouponService<TKey>>();
        services.AddScoped<ICreditService<TKey>, CreditService<TKey>>();
        services.AddScoped<IRefundService<TKey>, RefundService<TKey>>();

        // Replaceable defaults (NullCashierEventDispatcher is stateless — singleton is sufficient)
        services.TryAddSingleton<ICashierEventDispatcher, NullCashierEventDispatcher>();
        services.TryAddScoped<ICouponRepository, ConfigCouponRepository>();
        services.TryAddScoped<IPlanPriceResolver<TKey>, ConfigPlanPriceResolver<TKey>>();
#pragma warning disable CS0618 // Still registered until the obsolete hook is removed.
        services.TryAddScoped<IInvoiceGenerator<TKey>, NullInvoiceGenerator<TKey>>();
#pragma warning restore CS0618
        services.AddHostedService<InvoiceGeneratorGuard<TKey>>();

        return services;
    }
}
