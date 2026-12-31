using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Runs <see cref="SubscriptionSyncService{TKey}"/> every <see cref="SubscriptionSyncOptions.CheckInterval"/>.
/// Registered with the MollieNative engine; does nothing unless <see cref="SubscriptionSyncOptions.Enabled"/> is true.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public partial class SubscriptionSyncBackgroundService<TKey> : BackgroundService where TKey : IEquatable<TKey>
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SubscriptionSyncOptions _options;
    private readonly ILogger<SubscriptionSyncBackgroundService<TKey>> _logger;

    /// <summary>Initializes a new instance of <see cref="SubscriptionSyncBackgroundService{TKey}"/>.</summary>
    public SubscriptionSyncBackgroundService(IServiceScopeFactory scopeFactory, IOptions<CashierMollieOptions> options,
        ILogger<SubscriptionSyncBackgroundService<TKey>> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value.SubscriptionSync;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<SubscriptionSyncService<TKey>>().ProcessAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(_logger, ex);
            }

            await Task.Delay(_options.CheckInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Subscription sync pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception ex);
}
