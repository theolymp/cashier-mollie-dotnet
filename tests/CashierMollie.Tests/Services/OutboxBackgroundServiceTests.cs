using CashierMollie.Data;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace CashierMollie.Tests.Services;

/// <summary>The hosted service that redelivers outbox events and purges old ones.</summary>
public sealed class OutboxBackgroundServiceTests
{
    /// <summary>Counts scopes, one per pass plus one per purge; can fail a chosen one.</summary>
    private sealed class CountingScopeFactory(IServiceScopeFactory inner, int failOnCall = 0) : IServiceScopeFactory
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public IServiceScope CreateScope() => Interlocked.Increment(ref _calls) == failOnCall
            ? throw new InvalidOperationException("Simulated failure")
            : inner.CreateScope();
    }

    private readonly CashierMollieOptions _options = new();
    private readonly ServiceProvider _provider;

    public OutboxBackgroundServiceTests()
    {
        _options.Outbox.CheckInterval = TimeSpan.FromMilliseconds(10);
        string database = Guid.NewGuid().ToString();

        var services = new ServiceCollection();
        services.AddDbContext<CashierDbContext<string>>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton(Substitute.For<ICashierEventDispatcher>());
        services.AddSingleton(Options.Create(_options));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<ILogger<OutboxService<string>>>(NullLogger<OutboxService<string>>.Instance);
        services.AddScoped<OutboxService<string>>();
        _provider = services.BuildServiceProvider();
    }

    private CountingScopeFactory Factory(int failOnCall = 0) =>
        new(_provider.GetRequiredService<IServiceScopeFactory>(), failOnCall);

    private OutboxBackgroundService<string> Service(IServiceScopeFactory factory) =>
        new(factory, Options.Create(_options), NullLogger<OutboxBackgroundService<string>>.Instance);

    private async Task SeedAsync(string key, int? dispatchedDaysAgo = null)
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CashierDbContext<string>>();
        var at = DateTimeOffset.UtcNow.AddDays(-(dispatchedDaysAgo ?? 0));
        db.OutboxEvents.Add(new OutboxEvent
        {
            EventType = "unknown", Payload = "{}", DedupKey = key,
            DispatchedAt = dispatchedDaysAgo is null ? null : at, CreatedAt = at,
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<OutboxEvent>> RowsAsync()
    {
        using var scope = _provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CashierDbContext<string>>();
        return await db.OutboxEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "The background service did not get there in time.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task RunsAPassOverPendingEvents()
    {
        await SeedAsync("pending");
        var factory = Factory();
        using var service = Service(factory);

        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => factory.Calls >= 3);
        await service.StopAsync(CancellationToken.None);

        // An event type nobody knows cannot be dispatched; the pass records the attempt on the row.
        Assert.True(Assert.Single(await RowsAsync()).Attempts > 0);
    }

    [Fact]
    public async Task AFailedPassDoesNotEndTheLoop()
    {
        await SeedAsync("pending");
        var factory = Factory(failOnCall: 1);
        using var service = Service(factory);

        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => factory.Calls >= 4);
        await service.StopAsync(CancellationToken.None);

        Assert.True(Assert.Single(await RowsAsync()).Attempts > 0);
    }

    [Fact]
    public async Task PurgesAtStartAndNotOnEveryPass()
    {
        await SeedAsync("old-before-start", dispatchedDaysAgo: 100);
        var factory = Factory();
        using var service = Service(factory);

        await service.StartAsync(CancellationToken.None);
        await WaitForAsync(() => factory.Calls >= 3);
        await SeedAsync("old-after-start", dispatchedDaysAgo: 100);
        int seen = factory.Calls;
        await WaitForAsync(() => factory.Calls >= seen + 3);
        await service.StopAsync(CancellationToken.None);

        Assert.Equal("old-after-start", Assert.Single(await RowsAsync()).DedupKey);
    }

    [Fact]
    public async Task DisabledOutboxDoesNothing()
    {
        _options.Outbox.Enabled = false;
        var factory = Factory();
        using var service = Service(factory);

        await service.StartAsync(CancellationToken.None);
        await service.ExecuteTask!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, factory.Calls);
    }
}
