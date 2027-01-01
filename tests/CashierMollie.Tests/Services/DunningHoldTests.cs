using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Extensions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using SubscriptionResponse = Mollie.Api.Models.Subscription.Response.SubscriptionResponse;

namespace CashierMollie.Tests.Services;

/// <summary>A registered <see cref="IDunningHold{TKey}"/> suspends the cancellation for non-payment.</summary>
public sealed class DunningHoldTests : IDisposable
{
    private readonly List<object> _events = [];
    private readonly List<(LogLevel Level, string Message, Exception? Error)> _log = [];
    private readonly Hold _hold = new();
    private ServiceProvider? _services;
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private int _seeded;

    public void Dispose() => _services?.Dispose();

    private void Build(bool withHold = true)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CashierMollie:WebhookUrl"] = "https://shop.example/cashier/webhook",
            ["CashierMollie:Dunning:Enabled"] = "true",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(new Recording(_log)));
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ICashierEventDispatcher>(new Recorder(_events));
        if (withHold)
            services.AddSingleton<IDunningHold<string>>(_hold);
        string db = Guid.NewGuid().ToString();
        services.AddCashierMollie<string>(config, o => o.UseInMemoryDatabase(db));
        services.Replace(ServiceDescriptor.Singleton(_mollie));
        _mollie.GetSubscriptionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var response = Substitute.For<SubscriptionResponse>();
                response.Status = "active";
                return Task.FromResult(response);
            });
        _services = services.BuildServiceProvider();
    }

    private sealed class Hold : IDunningHold<string>
    {
        public Func<Subscription<string>, CancellationToken, bool> Answer { get; set; } = (_, _) => true;
        public List<long> Asked { get; } = [];
        public HashSet<long> Held { get; } = [];
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public int Released { get; private set; }
        public Func<long, Task> OnRelease { get; set; } = _ => Task.CompletedTask;

        public async ValueTask<IAsyncDisposable?> TryAcquireAsync(Subscription<string> subscription,
            CancellationToken ct = default)
        {
            Asked.Add(subscription.Id);
            bool held = Answer(subscription, ct);
            await Lock.WaitAsync(ct);
            if (held || Held.Contains(subscription.Id))
            {
                Lock.Release();
                return null;
            }

            return new Lease(this, subscription.Id);
        }

        private sealed class Lease(Hold hold, long id) : IAsyncDisposable
        {
            public async ValueTask DisposeAsync()
            {
                hold.Released++;
                hold.Lock.Release();
                await hold.OnRelease(id);
            }
        }
    }

    private sealed class Recorder(List<object> events) : ICashierEventDispatcher
    {
        public Task DispatchAsync<T>(T domainEvent, CancellationToken ct = default) where T : notnull
        {
            events.Add(domainEvent);
            return Task.CompletedTask;
        }
    }

    private sealed class Recording(List<(LogLevel, string, Exception?)> entries) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            entries.Add((logLevel, formatter(state, exception), exception));
        public void Dispose() { }
    }

    private async Task<T> With<T>(Func<IServiceProvider, Task<T>> action)
    {
        using var scope = _services!.CreateScope();
        return await action(scope.ServiceProvider);
    }

    private Task<int> ProcessAsync(CancellationToken ct = default) =>
        With(sp => sp.GetRequiredService<DunningService<string>>().ProcessAsync(ct));

    private Task<Subscription<string>> LoadAsync(long id) =>
        With(sp => sp.GetRequiredService<CashierDbContext<string>>().Subscriptions.AsNoTracking()
            .SingleAsync(s => s.Id == id));

    /// <summary>A past_due subscription registered at Mollie, <paramref name="daysAgo"/> days in debt.</summary>
    private Task<long> SeedAsync(double daysAgo = 14.1) => With(async sp =>
    {
        var db = sp.GetRequiredService<CashierDbContext<string>>();
        int n = ++_seeded;
        var since = DateTimeOffset.UtcNow.AddDays(-daysAgo);
        var sub = new Subscription<string>
        {
            OwnerId = "u1", Name = "default", Plan = "pro", PriceNet = 10m,
            MollieCustomerId = $"cst_{n}", MollieSubscriptionId = $"sub_{n}",
            Status = SubscriptionStatus.PastDue, PastDueSince = since,
        };
        db.Subscriptions.Add(sub);
        await db.SaveChangesAsync();
        db.Payments.Add(new Payment<string>
        {
            OwnerId = "u1", SubscriptionId = sub.Id, MolliePaymentId = $"tr_{n}", Status = "failed",
            Amount = 11.9m, AmountNet = 10m, Currency = "EUR", FailedAt = since,
        });
        await db.SaveChangesAsync();
        return sub.Id;
    });

    private Task AssertCancelledAtMollieAsync(Subscription<string> sub) =>
        _mollie.Received(1).CancelSubscriptionAsync(sub.MollieCustomerId!, sub.MollieSubscriptionId!,
            Arg.Any<CancellationToken>());

    [Fact]
    public async Task Held_NothingHappens_AndTheNextPassAsksAgain()
    {
        Build();
        long id = await SeedAsync();

        Assert.Equal(0, await ProcessAsync());
        Assert.Equal(0, await ProcessAsync());

        Assert.Equal([id, id], _hold.Asked);
        Assert.Empty(_mollie.ReceivedCalls());
        Assert.Null((await LoadAsync(id)).EndsAt);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Released_IsCancelledOnTheNextPass()
    {
        Build();
        long id = await SeedAsync();
        await ProcessAsync();
        _hold.Answer = (_, _) => false;

        Assert.Equal(1, await ProcessAsync());

        var sub = await LoadAsync(id);
        Assert.NotNull(sub.EndsAt);
        await AssertCancelledAtMollieAsync(sub);
        Assert.Contains(_events, e => e is SubscriptionCancelledForNonPayment<string>);
    }

    [Fact]
    public async Task NoHoldRegistered_CancelsAsBefore()
    {
        Build(withHold: false);
        long id = await SeedAsync();

        Assert.Equal(1, await ProcessAsync());

        var sub = await LoadAsync(id);
        Assert.NotNull(sub.EndsAt);
        await AssertCancelledAtMollieAsync(sub);
        Assert.Equal([typeof(SubscriptionCancelled<string>), typeof(SubscriptionCancelledForNonPayment<string>)],
            _events.Select(e => e.GetType()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // an OperationCanceledException of its own, e.g. a timeout; ct is not cancelled
    public async Task HoldThrows_ThatOneIsNotCancelled_ErrorIsLogged_OthersGoOn(bool timeout)
    {
        Build();
        long broken = await SeedAsync();
        long other = await SeedAsync();
        Exception thrown = timeout ? new TaskCanceledException("timeout") : new InvalidOperationException("boom");
        _hold.Answer = (s, _) => s.Id == broken ? throw thrown : false;

        Assert.Equal(1, await ProcessAsync());

        Assert.Null((await LoadAsync(broken)).EndsAt);
        Assert.NotNull((await LoadAsync(other)).EndsAt);
        Assert.Contains(_log, l => l.Level == LogLevel.Error && ReferenceEquals(l.Error, thrown));
        Assert.All(_events, e => Assert.Equal(other, e switch
        {
            SubscriptionCancelled<string> c => c.Subscription.Id,
            SubscriptionCancelledForNonPayment<string> n => n.Subscription.Id,
            _ => -1,
        }));
    }

    [Fact]
    public async Task CallerCancels_WhileTheHoldIsAsked_TheCancellationIsNotSwallowed()
    {
        Build();
        long first = await SeedAsync();
        long second = await SeedAsync();
        using var cts = new CancellationTokenSource();
        _hold.Answer = (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return false;
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessAsync(cts.Token));

        Assert.Single(_hold.Asked);
        Assert.Empty(_mollie.ReceivedCalls());
        Assert.Null((await LoadAsync(first)).EndsAt);
        Assert.Null((await LoadAsync(second)).EndsAt);
    }

    /// <summary>What a consumer does to set a hold: same lock, then look whether it is too late.</summary>
    private async Task<bool> SetHoldAsync(long id)
    {
        await _hold.Lock.WaitAsync();
        try
        {
            if ((await LoadAsync(id)).EndsAt is not null)
                return false;
            _hold.Held.Add(id);
            return true;
        }
        finally
        {
            _hold.Lock.Release();
        }
    }

    private void WhenMollieCancels(Func<Task> answer) =>
        _mollie.CancelSubscriptionAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => answer());

    [Fact]
    public async Task AHoldSetWhileCancelling_WaitsAndIsTooLate()
    {
        Build();
        long id = await SeedAsync();
        _hold.Answer = (_, _) => false;
        Task<bool>? setting = null;
        bool slippedIn = false;
        WhenMollieCancels(() =>
        {
            setting = SetHoldAsync(id);
            slippedIn = setting.IsCompleted;
            return Task.CompletedTask;
        });
        DateTimeOffset? endsAtOnRelease = null;
        int eventsOnRelease = -1;
        _hold.OnRelease = async released =>
        {
            eventsOnRelease = _events.Count;
            endsAtOnRelease = (await LoadAsync(released)).EndsAt;
        };

        Assert.Equal(1, await ProcessAsync());

        Assert.False(slippedIn);
        Assert.False(await setting!);
        Assert.NotNull(endsAtOnRelease);
        Assert.Equal(0, eventsOnRelease);
    }

    [Fact]
    public async Task AHoldSetBefore_IsHonoured_AndTheLockIsFree()
    {
        Build();
        long id = await SeedAsync();
        _hold.Answer = (_, _) => false;
        Assert.True(await SetHoldAsync(id));

        Assert.Equal(0, await ProcessAsync());

        Assert.Empty(_mollie.ReceivedCalls());
        Assert.Equal(1, _hold.Lock.CurrentCount);
    }

    [Fact]
    public async Task MollieRefuses_TheLeaseIsReleased()
    {
        Build();
        long id = await SeedAsync();
        _hold.Answer = (_, _) => false;
        int heldDuringCall = -1;
        WhenMollieCancels(() =>
        {
            heldDuringCall = _hold.Lock.CurrentCount;
            throw new InvalidOperationException("mollie down");
        });

        Assert.Equal(0, await ProcessAsync());

        Assert.Equal(0, heldDuringCall);
        Assert.Equal(1, _hold.Released);
        Assert.Null((await LoadAsync(id)).EndsAt);
    }

    [Fact]
    public async Task CallerCancels_DuringTheMollieCall_TheLeaseIsReleased()
    {
        Build();
        long id = await SeedAsync();
        _hold.Answer = (_, _) => false;
        using var cts = new CancellationTokenSource();
        int heldDuringCall = -1;
        WhenMollieCancels(() =>
        {
            heldDuringCall = _hold.Lock.CurrentCount;
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProcessAsync(cts.Token));

        Assert.Equal(0, heldDuringCall);
        Assert.Equal(1, _hold.Released);
        Assert.Null((await LoadAsync(id)).EndsAt);
    }

    [Fact]
    public async Task CallerCancels_AfterMollieCancelled_TheEndDateIsStillSaved()
    {
        Build();
        long id = await SeedAsync();
        _hold.Answer = (_, _) => false;
        using var cts = new CancellationTokenSource();
        WhenMollieCancels(() =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        });

        await ProcessAsync(cts.Token);

        Assert.NotNull((await LoadAsync(id)).EndsAt);
        Assert.Equal(1, _hold.Released);
    }

    [Fact]
    public async Task ReleaseThrows_ItIsLogged_AndTheEventsAreStillSent()
    {
        Build();
        await SeedAsync();
        _hold.Answer = (_, _) => false;
        var thrown = new InvalidOperationException("unlock failed");
        _hold.OnRelease = _ => throw thrown;

        Assert.Equal(1, await ProcessAsync());

        Assert.Contains(_log, l => l.Level == LogLevel.Error && ReferenceEquals(l.Error, thrown));
        Assert.Equal(2, _events.Count);
    }

    [Fact]
    public async Task Reminders_AreSentWithoutAskingTheHold()
    {
        Build();
        await SeedAsync(daysAgo: 3.1);

        Assert.Equal(1, await ProcessAsync());

        Assert.IsType<DunningReminderDue<string>>(Assert.Single(_events));
        Assert.Empty(_hold.Asked);
    }
}
