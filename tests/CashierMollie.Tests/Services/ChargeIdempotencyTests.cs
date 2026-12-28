using Microsoft.Extensions.Logging;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Mollie.Api.Models.Payment.Response;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace CashierMollie.Tests.Services;

/// <summary>
/// One key, one charge: across repeats however late, crashes, lost answers and concurrent calls.
/// On SQLite, which enforces the unique index; InMemory does not.
/// </summary>
public sealed class ChargeIdempotencyTests : IDisposable
{
    private readonly SqliteTestDatabase<string> _database = new();
    private readonly FakeMollieClient _fake = new();
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _dispatcher = Substitute.For<ICashierEventDispatcher>();
    private readonly CashierMollieOptions _options = new() { Currency = "EUR", WebhookUrl = "https://example.test/cashier/webhook" };
    private readonly Clock _clock = new();
    private readonly TestBillable _owner = new("user-1", "cst_1", "mdt_1");

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    public void Dispose() => _database.Dispose();

    private IChargeBuilder<string> Charge(IMollieClientService? mollie = null, string key = "order-1",
        decimal amount = 9.99m, CashierDbContext<string>? db = null, TestBillable? owner = null, ILogger<CashierService<string>>? logger = null) =>
        new CashierService<string>(db ?? _database.NewContext(), Substitute.For<IBillingEngine<string>>(),
                mollie ?? _mollie, _dispatcher, Microsoft.Extensions.Options.Options.Create(_options),
                logger ?? (ILogger<CashierService<string>>)NullLogger<CashierService<string>>.Instance, _clock)
            .NewCharge(owner ?? _owner, amount, key);

    /// <summary>The Idempotency-Key the Mollie client would send now.</summary>
    private static string? SentKey() => (string?)typeof(CashierService<>).Assembly
        .GetType("CashierMollie.Services.MollieIdempotency")!
        .GetProperty("Current", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public
            | System.Reflection.BindingFlags.NonPublic)!.GetValue(null);

    private async Task<TestBillable> FakeOwner()
    {
        var customer = (await _fake.CreateCustomerAsync("u")).Id;
        return new TestBillable("user-1", customer, _fake.AddMandate(customer));
    }

    private static PaymentResponse Payment(string id)
    {
        var response = Substitute.For<PaymentResponse>();
        response.Id = id;
        response.Status = "open";
        return response;
    }

    private void Creates(Func<Task<PaymentResponse>> answer) =>
        _mollie.CreateRecurringPaymentAsync(default!, default!, default, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(_ => answer());

    private int Sent() => _mollie.ReceivedCalls()
        .Count(c => c.GetMethodInfo().Name == nameof(IMollieClientService.CreateRecurringPaymentAsync));

    private void Finds(PaymentResponse? payment) =>
        _mollie.FindCustomerPaymentAsync(default!, default!, default!, default, default).ReturnsForAnyArgs(payment);

    [Fact]
    public async Task ARepeatDaysLater_ReturnsTheFirstCharge()
    {
        var owner = await FakeOwner();
        var first = await Charge(_fake, owner: owner).CreateAsync();
        _clock.Now = _clock.Now.AddDays(3);

        var again = await Charge(_fake, owner: owner).CreateAsync();

        Assert.Single(_fake.Payments);
        Assert.Equal(first.Payment.Id, again.Payment.Id);
        Assert.Equal(first.Order.Id, again.Order.Id);
        await _dispatcher.Received(1).DispatchAsync(Arg.Any<OrderCreated<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(1999, "EUR", "one", "a")]
    [InlineData(999, "USD", "one", "a")]
    [InlineData(999, "EUR", "two", "a")]
    [InlineData(999, "EUR", "one", "b")]
    public async Task TheSameKeyForOtherContent_IsRefused(int cents, string currency, string description, string meta)
    {
        var owner = await FakeOwner();
        await Charge(_fake, owner: owner).WithDescription("one").WithMetadata(new() { ["k"] = "a" }).CreateAsync();
        _options.Currency = currency;

        await Assert.ThrowsAsync<ChargeConflictException>(() => Charge(_fake, amount: cents / 100m, owner: owner)
            .WithDescription(description).WithMetadata(new() { ["k"] = meta }).CreateAsync());

        Assert.Single(_fake.Payments);
    }

    [Fact]
    public async Task KeysDifferingOnlyInCase_AreTwoCharges()
    {
        var owner = await FakeOwner();
        await Charge(_fake, key: "abc", owner: owner).CreateAsync();
        await Charge(_fake, key: "ABC", owner: owner).CreateAsync();

        Assert.Equal(2, _fake.Payments.Count);
    }

    private sealed class CrashOnRecord : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            eventData.Context!.ChangeTracker.Entries<Payment<string>>().Any()
                ? throw new InvalidOperationException("crash")
                : ValueTask.FromResult(result);
    }

    private CashierDbContext<string> Crashing()
    {
        using var db = _database.NewContext();
        var options = new DbContextOptionsBuilder<CashierDbContext<string>>()
            .UseSqlite(db.Database.GetDbConnection())
            .AddInterceptors(new CrashOnRecord())
            .Options;
        return new CashierDbContext<string>(options);
    }

    [Fact]
    public async Task ACrashBetweenTheCallAndTheRecord_IsFoundAtMollie_NotChargedAgain()
    {
        var owner = await FakeOwner();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Charge(_fake, db: Crashing(), owner: owner).CreateAsync());
        _clock.Now = _clock.Now.AddHours(2);

        var again = await Charge(_fake, owner: owner).CreateAsync();

        Assert.Single(_fake.Payments);
        Assert.Equal(_fake.Payments.Single().Id, again.Payment.MolliePaymentId);
        using var check = _database.NewContext();
        Assert.Single(check.Payments);
        Assert.Single(check.Orders);
    }

    [Fact]
    public async Task ACrashForANewCustomer_RepeatsOnThatCustomer()
    {
        var owner = new TestBillable("user-9");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Charge(_fake, db: Crashing(), owner: owner).CreateAsync());
        _clock.Now = _clock.Now.AddHours(2);
        var reloaded = new TestBillable("user-9"); // the consumer never saved the customer id

        var again = await Charge(_fake, owner: reloaded).CreateAsync();

        Assert.Single(_fake.Payments);
        Assert.True(again.RequiresAction);
        Assert.Equal(owner.MollieCustomerId, reloaded.MollieCustomerId);
    }

    [Fact]
    public async Task ALostAnswer_IsUnresolved_AndTheRepeatRecordsThePaymentMollieHas()
    {
        Creates(() => Task.FromException<PaymentResponse>(new TimeoutException()));
        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());
        var found = Payment("tr_1");
        Finds(found);

        var again = await Charge().CreateAsync();

        Assert.Equal("tr_1", again.Payment.MolliePaymentId);
        Assert.Equal(1, Sent());
    }

    [Fact]
    public async Task ARequestThatNeverArrived_IsSentAgain_OnlyAfterItCanNoLongerRun()
    {
        var keys = new List<string?>();
        Creates(() =>
        {
            keys.Add(SentKey());
            return keys.Count == 1
                ? Task.FromException<PaymentResponse>(new TimeoutException())
                : Task.FromResult(Payment("tr_2"));
        });
        Finds(null);
        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());
        Assert.Equal(1, Sent());

        _clock.Now = _clock.Now.AddHours(2);
        var sent = await Charge().CreateAsync();

        Assert.Equal("tr_2", sent.Payment.MolliePaymentId);
        Assert.Equal(2, Sent());
        Assert.Equal(keys[0], keys[1]);
        Assert.NotNull(keys[0]);
    }

    [Fact]
    public async Task WhenMollieCannotBeAsked_NothingIsSent_AndItIsReportedOnce()
    {
        Creates(() => Task.FromException<PaymentResponse>(new TimeoutException()));
        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());
        _mollie.FindCustomerPaymentAsync(default!, default!, default!, default, default)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("too many pages"));
        _clock.Now = _clock.Now.AddHours(2);

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());
        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());

        Assert.Equal(1, Sent());
        using var check = _database.NewContext();
        Assert.NotNull(check.Charges.Single().UnresolvedSince);
        await _dispatcher.Received(1).DispatchAsync(
            Arg.Is<ChargeUnresolved<string>>(e => e.IdempotencyKey == "order-1"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARefusalByMollie_FreesTheKey()
    {
        Creates(() => Task.FromException<PaymentResponse>(new FakeMollieException("no mandate", 422)));
        await Assert.ThrowsAsync<FakeMollieException>(() => Charge().CreateAsync());
        Creates(() => Task.FromResult(Payment("tr_3")));

        var result = await Charge(amount: 5m).CreateAsync();

        Assert.Equal("tr_3", result.Payment.MolliePaymentId);
    }

    [Fact]
    public async Task ASecondCallWhileTheFirstIsRunning_SendsNothing()
    {
        var answer = new TaskCompletionSource<PaymentResponse>();
        Creates(() => answer.Task);
        Finds(null);
        var first = Charge().CreateAsync();

        await Assert.ThrowsAsync<ChargeUnresolvedException>(
            () => Charge().CreateAsync().WaitAsync(TimeSpan.FromSeconds(10)));
        answer.SetResult(Payment("tr_4"));

        Assert.Equal("tr_4", (await first).Payment.MolliePaymentId);
        Assert.Equal(1, Sent());
    }

    /// <summary>Runs <paramref name="other"/> just before the first save that matches.</summary>
    private sealed class Overtake(EntityState state, Func<CashierDbContext<string>, Charge<string>, Task> other)
        : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var mine = eventData.Context!.ChangeTracker.Entries<Charge<string>>().FirstOrDefault(e => e.State == state);
            if (!_done && mine is not null)
            {
                _done = true;
                await other((CashierDbContext<string>)eventData.Context, mine.Entity);
            }

            return result;
        }
    }

    /// <summary>Holds the caller up right after its first save.</summary>
    private sealed class HeldUp(Func<Task> meanwhile) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!_done)
            {
                _done = true;
                await meanwhile();
            }

            return result;
        }
    }

    [Fact]
    public async Task AProcessHeldUpBeforeSending_SendsNothing_AfterARepeatTookOver()
    {
        Creates(() => Task.FromResult(Payment("tr_8")));
        Finds(null);
        var held = new HeldUp(async () =>
        {
            _clock.Now = _clock.Now.AddMinutes(10);
            await Charge().CreateAsync();
        });

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge(db: With(held)).CreateAsync());

        Assert.Equal(1, Sent());
    }

    [Fact]
    public async Task ARepeatHeldUpAfterItsClaim_SendsNothing()
    {
        Creates(() => Task.FromException<PaymentResponse>(new TimeoutException()));
        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());
        Finds(null);
        _clock.Now = _clock.Now.AddHours(2);
        var held = new HeldUp(() =>
        {
            _clock.Now = _clock.Now.AddMinutes(2);
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge(db: With(held)).CreateAsync());

        Assert.Equal(1, Sent()); // only the lost one
    }

    [Theory]
    [InlineData("paid")]
    [InlineData("failed")]
    public async Task AFinalStatusAtOnce_IsStamped(string status)
    {
        var response = Payment("tr_9");
        response.Status = status;
        Creates(() => Task.FromResult(response));

        await Charge().CreateAsync();

        using var check = _database.NewContext();
        var payment = check.Payments.Single();
        Assert.Equal(status == "paid" ? _clock.Now : null, payment.PaidAt);
        Assert.Equal(status == "failed" ? _clock.Now : null, payment.FailedAt);
    }

    [Fact]
    public async Task ALostAnswer_IsLoggedWithWhatToDo()
    {
        Creates(() => Task.FromException<PaymentResponse>(new TimeoutException()));
        var logger = new RecordingLogger();

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge(logger: logger).CreateAsync());

        using var check = _database.NewContext();
        var error = Assert.Single(logger.Errors);
        Assert.Contains(check.Charges.Single().Reference, error, StringComparison.Ordinal);
        Assert.Contains("repeat with the same key", error, StringComparison.Ordinal);
    }

    private sealed class RecordingLogger : ILogger<CashierService<string>>
    {
        public List<string> Errors { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
                Errors.Add(formatter(state, exception));
        }
    }

    private CashierDbContext<string> With(IInterceptor interceptor)
    {
        using var db = _database.NewContext();
        var options = new DbContextOptionsBuilder<CashierDbContext<string>>()
            .UseSqlite(db.Database.GetDbConnection())
            .AddInterceptors(interceptor)
            .Options;
        return new CashierDbContext<string>(options);
    }

    [Fact]
    public async Task AConcurrentCallThatStoredTheKeyFirst_WinsTheUniqueIndex()
    {
        Creates(() => Task.FromResult(Payment("tr_5")));
        var overtake = new Overtake(EntityState.Added, async (_, _) => await Charge().CreateAsync());

        var loser = await Charge(db: With(overtake)).CreateAsync();

        Assert.Equal("tr_5", loser.Payment.MolliePaymentId);
        Assert.Equal(1, Sent());
        using var check = _database.NewContext();
        Assert.Single(check.Charges);
        Assert.Single(check.Payments);
    }

    [Fact]
    public async Task TwoLateRepeats_OnlyOneSends()
    {
        Creates(() => Task.FromException<PaymentResponse>(new TimeoutException()));
        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());
        Finds(null);
        _clock.Now = _clock.Now.AddHours(2);
        Creates(() => Task.FromResult(Payment("tr_6")));
        var overtake = new Overtake(EntityState.Modified, async (_, _) => await Charge().CreateAsync());

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge(db: With(overtake)).CreateAsync());

        Assert.Equal(2, Sent()); // the lost one and one repeat
    }

    [Fact]
    public async Task InsideATransaction_ItRefuses_BeforeMollieIsAsked()
    {
        using var db = _database.NewContext();
        await using var transaction = await db.Database.BeginTransactionAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => Charge(db: db).CreateAsync());

        Assert.Empty(_mollie.ReceivedCalls());
    }

    private async Task Webhook(string paymentId)
    {
        var webhook = new WebhookService<string>(_database.NewContext(), _fake, _dispatcher,
            Microsoft.Extensions.Options.Options.Create(_options), NullLogger<WebhookService<string>>.Instance);
        await webhook.HandlePaymentAsync(paymentId);
    }

    [Fact]
    public async Task TheWebhook_RecordsAChargeWhoseRecordWasLost()
    {
        var owner = await FakeOwner();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Charge(_fake, db: Crashing(), owner: owner).CreateAsync());
        var id = _fake.Payments.Single().Id;
        _fake.SetPaymentStatus(id, "paid");

        await Webhook(id);
        await Webhook(id);

        using var check = _database.NewContext();
        Assert.Equal("paid", check.Payments.Single().Status);
        Assert.Single(check.Orders);
        await _dispatcher.Received(1).DispatchAsync(Arg.Any<OrderCreated<string>>(), Arg.Any<CancellationToken>());
        await _dispatcher.Received(1).DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACrashBetweenTheTwoSaves_IsCompletedLater_WithBothEvents(bool byWebhook)
    {
        var owner = await FakeOwner();
        var crash = new Overtake(EntityState.Modified, (_, _) => throw new InvalidOperationException("crash"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Charge(_fake, db: With(crash), owner: owner).CreateAsync());
        Assert.Empty(_dispatcher.ReceivedCalls());
        _fake.SetPaymentStatus(_fake.Payments.Single().Id, "paid");

        if (byWebhook)
            await Webhook(_fake.Payments.Single().Id);
        else
            await Charge(_fake, owner: owner).CreateAsync();

        using var check = _database.NewContext();
        Assert.Equal("paid", check.Payments.Single().Status);
        Assert.Single(_fake.Payments);
        await _dispatcher.Received(1).DispatchAsync(Arg.Any<OrderCreated<string>>(), Arg.Any<CancellationToken>());
        await _dispatcher.Received(1).DispatchAsync(Arg.Any<OrderPaymentPaid<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AHungSendThatEndsAfterARepeat_KeepsBothPayments_AndReportsIt()
    {
        var answer = new TaskCompletionSource<PaymentResponse>();
        Creates(() => answer.Task);
        Finds(null);
        var hung = Charge().CreateAsync();
        _clock.Now = _clock.Now.AddHours(2);
        Creates(() => Task.FromResult(Payment("tr_second")));
        await Charge().CreateAsync();

        answer.SetResult(Payment("tr_first"));
        await hung;

        using var check = _database.NewContext();
        Assert.Equal("tr_second", check.Charges.Single().MolliePaymentId);
        Assert.Equal(2, check.Payments.Count());
        await _dispatcher.Received(1).DispatchAsync(
            Arg.Is<ChargeUnresolved<string>>(e => e.Reason.Contains("tr_first")), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARequestTimeout_KeepsTheKey()
    {
        Creates(() => Task.FromException<PaymentResponse>(new FakeMollieException("Request Timeout", 408)));

        await Assert.ThrowsAsync<ChargeUnresolvedException>(() => Charge().CreateAsync());

        using var check = _database.NewContext();
        Assert.Single(check.Charges);
    }

    [Fact]
    public void MoreThanTwoDecimals_AreRefused() =>
        Assert.Throws<ArgumentException>(() => Charge(amount: 9.999m));

    [Fact]
    public async Task TheLoserOfTheFirstCall_TakesTheWinnersCustomer()
    {
        var winner = new TestBillable("user-9");
        var loser = new TestBillable("user-9");
        var overtake = new Overtake(EntityState.Added,
            async (_, _) => await Charge(_fake, owner: winner).CreateAsync());

        await Charge(_fake, db: With(overtake), owner: loser).CreateAsync();

        Assert.Equal(winner.MollieCustomerId, loser.MollieCustomerId);
    }

    [Fact]
    public async Task ARepeatOfAPaidCheckout_AsksForNoAction()
    {
        var owner = new TestBillable("user-9");
        var first = await Charge(_fake, owner: owner).CreateAsync();
        Assert.True(first.RequiresAction);
        _fake.SetPaymentStatus(first.Payment.MolliePaymentId, "paid");

        var again = await Charge(_fake, owner: owner).CreateAsync();

        Assert.Equal(again.CheckoutUrl is not null, again.RequiresAction);
    }

    [RequiresPostgresFact]
    public async Task AConcurrentCallThatStoredTheKeyFirst_WinsTheUniqueIndex_Postgres()
    {
        await using var pg = await PostgresTestServer.CreateAsync<string>();
        Creates(() => Task.FromResult(Payment("tr_7")));
        var overtake = new Overtake(EntityState.Added,
            async (_, _) => await Charge(db: pg.NewContext()).CreateAsync());

        var loser = await Charge(db: pg.NewContext([overtake])).CreateAsync();

        Assert.Equal("tr_7", loser.Payment.MolliePaymentId);
        Assert.Equal(1, Sent());
        using var check = pg.NewContext();
        Assert.Single(check.Charges);
        Assert.Single(check.Payments);
    }
}
