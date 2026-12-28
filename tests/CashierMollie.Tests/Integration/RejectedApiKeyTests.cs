using CashierMollie.Data;
using CashierMollie.Exceptions;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using CashierMollie.Tests.TestHelpers;
using CashierMollie.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CashierMollie.Tests.Integration;

/// <summary>A revoked key must be loud, and must not turn a due charge into a settled or failed one.</summary>
public sealed class RejectedApiKeyTests : IDisposable
{
    private readonly CashierDbContext<string> _db = TestDbContextFactory.Create();
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _dispatcher = Substitute.For<ICashierEventDispatcher>();
    private readonly ManagedBillingEngine<string> _engine;

    public RejectedApiKeyTests() => _engine = new ManagedBillingEngine<string>(_db, _mollie, _dispatcher,
        Options.Create(new CashierMollieOptions { Currency = "EUR", WebhookUrl = "/cashier/webhook" }),
        NullLogger<ManagedBillingEngine<string>>.Instance,
        new CouponService<string>(_db, Substitute.For<ICouponRepository>(), _dispatcher));

    public void Dispose() => _db.Dispose();

    private async Task Due(bool localMandate)
    {
        var subscription = new Subscription<string>
        {
            OwnerId = "u1",
            Name = "main",
            Plan = "pro",
            MollieCustomerId = "cst_1",
            Status = SubscriptionStatus.Active,
        };
        _db.Subscriptions.Add(subscription);
        await _db.SaveChangesAsync();
        _db.OrderItems.Add(new OrderItem<string>
        {
            SubscriptionId = subscription.Id,
            OwnerId = "u1",
            Description = "pro",
            Currency = "EUR",
            UnitPrice = 9.99m,
            Quantity = 1,
            ProcessAt = DateTimeOffset.UtcNow.AddDays(-1),
        });
        if (localMandate)
        {
            _db.Payments.Add(new Payment<string>
            {
                OwnerId = "u1",
                MolliePaymentId = "tr_first",
                MollieMandateId = "mdt_1",
                Status = "paid",
                Amount = 0.01m,
                Currency = "EUR",
            });
        }
        await _db.SaveChangesAsync();
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(403, true)]
    [InlineData(401, false)] // the mandate lookup is the call that is rejected
    public async Task ARejectedKey_ThrowsAndLeavesTheItemDue(int status, bool localMandate)
    {
        await Due(localMandate);
        var rejected = new FakeMollieException("Unauthorized Request", status);
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ThrowsAsyncForAnyArgs(rejected);
        _mollie.GetMandateListAsync(default!, default).ThrowsAsyncForAnyArgs(rejected);

        await Assert.ThrowsAsync<MollieCredentialsRejectedException>(() => _engine.ProcessDueItemsAsync());

        var item = Assert.Single(_db.OrderItems);
        Assert.Null(item.ProcessedAt);
        Assert.Null(item.MolliePaymentStatus);
        Assert.Equal(SubscriptionStatus.Active, _db.Subscriptions.Single().Status);
        Assert.DoesNotContain(_db.Payments, p => p.Status == "failed");
        Assert.Empty(_db.Orders);
        Assert.Empty(_dispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task ARejectedKeyOnTheLookupOfAnInterruptedCharge_ThrowsAndKeepsTheMark()
    {
        await Due(localMandate: true);
        _db.OrderItems.Single().MolliePaymentStatus = "charging";
        await _db.SaveChangesAsync();
        _mollie.FindCustomerPaymentAsync(default!, default!, default!, default, default)
            .ThrowsAsyncForAnyArgs(new FakeMollieException("Unauthorized Request", 401));

        await Assert.ThrowsAsync<MollieCredentialsRejectedException>(() => _engine.ProcessDueItemsAsync());

        // Still "charging": it may be at Mollie, so it is looked up again and not sent blind.
        var item = Assert.Single(_db.OrderItems);
        Assert.Null(item.ProcessedAt);
        Assert.Equal("charging", item.MolliePaymentStatus);
        Assert.Empty(_dispatcher.ReceivedCalls());
    }

    [Fact]
    public async Task ARejectedKeyOnAOneOffCharge_ThrowsAndFreesTheIdempotencyKey()
    {
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ThrowsAsyncForAnyArgs(new FakeMollieException("Unauthorized Request", 401));
        var builder = new ChargeBuilder<string>(_db, _mollie, _dispatcher,
            new CashierMollieOptions { Currency = "EUR", WebhookUrl = "/cashier/webhook" },
            new TestBillable("u1", "cst_1", "mdt_1"), 9.99m, "key-1");

        await Assert.ThrowsAsync<MollieCredentialsRejectedException>(() => builder.CreateAsync());

        Assert.Empty(_db.Charges);
        Assert.Empty(_db.Payments);
    }

    [Theory]
    [InlineData(401, LogLevel.Critical)]
    [InlineData(404, null)]
    public async Task TheStartupCheck_ReportsOnlyARejectedKey(int status, LogLevel? expected)
    {
        _mollie.GetPaymentAsync(default!, default).ThrowsAsyncForAnyArgs(new FakeMollieException("x", status));
        var services = new ServiceCollection().AddSingleton(_mollie).BuildServiceProvider();
        var logger = new Recording();
        var sut = new CashierStartupDiagnostics(
            Options.Create(new CashierMollieOptions { WebhookUrl = "https://shop.example/hook" }), logger,
            services.GetRequiredService<IServiceScopeFactory>());

        await sut.StartAsync(default);
        await logger.Checked.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(expected, logger.Levels.Where(l => l >= LogLevel.Warning).Cast<LogLevel?>().SingleOrDefault());
    }

    private sealed class Recording : ILogger<CashierStartupDiagnostics>
    {
        public List<LogLevel> Levels { get; } = [];

        /// <summary>Set by the check's own entry: Debug for an accepted key, Critical for a rejected one.</summary>
        public TaskCompletionSource Checked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Levels.Add(logLevel);
            if (logLevel is LogLevel.Debug or LogLevel.Critical)
                Checked.TrySetResult();
        }
    }
}
