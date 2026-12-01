using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Runs <see cref="OutboxService{TKey}.ProcessAsync"/> every <see cref="OutboxOptions.CheckInterval"/>.
/// About once an hour it also deletes old dispatched events (<see cref="OutboxOptions.RetentionDays"/>).
/// Returns at once when <see cref="OutboxOptions.Enabled"/> is false.
/// </summary>
public partial class OutboxBackgroundService<TKey> : BackgroundService where TKey : IEquatable<TKey>
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly OutboxOptions _options;
    private readonly ILogger<OutboxBackgroundService<TKey>> _logger;
    private static readonly TimeSpan PurgeInterval = TimeSpan.FromHours(1);

    /// <summary>Initializes a new instance of <see cref="OutboxBackgroundService{TKey}"/>.</summary>
    public OutboxBackgroundService(IServiceScopeFactory scopeFactory, IOptions<CashierMollieOptions> options,
        ILogger<OutboxBackgroundService<TKey>> logger)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value.Outbox;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
            return;

        long lastPurge = 0;
        bool purged = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<OutboxService<TKey>>().ProcessAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogPassFailed(_logger, ex);
            }

            if (!purged || System.Diagnostics.Stopwatch.GetElapsedTime(lastPurge) >= PurgeInterval)
            {
                purged = true;
                lastPurge = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    using var scope = _scopeFactory.CreateScope();
                    int deleted = await scope.ServiceProvider.GetRequiredService<OutboxService<TKey>>().PurgeAsync(stoppingToken);
                    if (deleted > 0)
                        LogPurged(_logger, deleted);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    LogPurgeFailed(_logger, ex);
                }
            }

            await Task.Delay(_options.CheckInterval, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Deleted {Count} dispatched outbox events past their retention")]
    private static partial void LogPurged(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox purge failed")]
    private static partial void LogPurgeFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Outbox pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception ex);
}
