using CashierMollie.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Runs <see cref="IRefundService{TKey}.ResumePendingAsync"/> every
/// <see cref="RefundRecoveryOptions.CheckInterval"/>. Returns at once when
/// <see cref="RefundRecoveryOptions.Enabled"/> is false.
/// </summary>
public partial class RefundRecoveryBackgroundService<TKey> : BackgroundService where TKey : IEquatable<TKey>
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly RefundRecoveryOptions _options;
    private readonly ILogger<RefundRecoveryBackgroundService<TKey>> _logger;

    /// <summary>Initializes a new instance of <see cref="RefundRecoveryBackgroundService{TKey}"/>.</summary>
    public RefundRecoveryBackgroundService(IServiceScopeFactory scopeFactory,
        IOptions<CashierMollieOptions> options, ILogger<RefundRecoveryBackgroundService<TKey>> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value.RefundRecovery;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;

        while (!stoppingToken.IsCancellationRequested)
        {
            // The delay comes first: a host that just started has its database to get ready.
            await Task.Delay(_options.CheckInterval, stoppingToken);
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<IRefundService<TKey>>()
                    .ResumePendingAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(_logger, ex);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Resuming pending refunds failed; is the table cashier_refund_requests migrated?")]
    private static partial void LogPassFailed(ILogger logger, Exception ex);
}
