using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using CashierMollie.Services;
using CashierMollie.Testing;
using CashierMollie.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Mollie.Api.Models.Payment.Response;
using NSubstitute;

namespace CashierMollie.Tests.Services;

public class ChargeBuilderTests : IDisposable
{
    private readonly CashierDbContext<string> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _dispatcher;
    private readonly CashierMollieOptions _options;
    private readonly TestBillable _ownerWithMandate;
    private readonly TestBillable _ownerWithoutMandate;

    public ChargeBuilderTests()
    {
        _db = TestDbContextFactory.Create();
        _mollieClient = Substitute.For<IMollieClientService>();
        _dispatcher = Substitute.For<ICashierEventDispatcher>();
        _options = new CashierMollieOptions
        {
            ApiKey = "test_xxx",
            Currency = "EUR",
            WebhookUrl = "/cashier/webhook",
            FirstPaymentRedirectUrl = "/billing/success",
        };
        _ownerWithMandate = new TestBillable("user-1", "cst_test", "mdt_test");
        _ownerWithoutMandate = new TestBillable("user-2", "cst_test2");
    }

    private static PaymentResponse CreateMockPaymentResponse(string id, string status, string? checkoutUrl = null)
    {
        var response = Substitute.For<PaymentResponse>();
        response.Id = id;
        response.Status = status;
        if (checkoutUrl != null)
        {
            var links = Substitute.For<PaymentResponseLinks>();
            var checkoutLink = Substitute.For<Mollie.Api.Models.Url.UrlLink>();
            checkoutLink.Href = checkoutUrl;
            links.Checkout = checkoutLink;
            response.Links = links;
        }
        return response;
    }

    [Fact]
    public async Task CreateAsync_WithMandate_CreatesDirectPayment()
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_direct", "pending"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 9.99m);

        var result = await builder.CreateAsync();

        Assert.NotNull(result.Payment);
        Assert.Equal("tr_direct", result.Payment.MolliePaymentId);
        Assert.Null(result.CheckoutUrl);
        Assert.False(result.RequiresAction);
    }

    [Fact]
    public async Task CreateAsync_WithoutMandate_RequiresCheckout()
    {
        _mollieClient.CreateFirstPaymentAsync(
            Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_first", "open", "https://checkout.mollie.com/xxx"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithoutMandate, 9.99m);

        var result = await builder.CreateAsync();

        Assert.NotNull(result.Payment);
        Assert.Equal("tr_first", result.Payment.MolliePaymentId);
        Assert.Equal("https://checkout.mollie.com/xxx", result.CheckoutUrl);
        Assert.True(result.RequiresAction);
    }

    [Fact]
    public async Task CreateAsync_CreatesOrderRecord()
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_order", "pending"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 15.00m);

        var result = await builder.CreateAsync();

        Assert.NotNull(result.Order);
        Assert.Equal("user-1", result.Order.OwnerId);
        Assert.Equal(15.00m, result.Order.Total);
        Assert.Equal(15.00m, result.Order.Subtotal);
        Assert.Equal(15.00m, result.Order.TotalDue);
        Assert.Equal("EUR", result.Order.Currency);
        Assert.Equal("tr_order", result.Order.MolliePaymentId);

        // Verify order persisted in DB
        var savedOrder = await _db.Orders.FindAsync(result.Order.Id);
        Assert.NotNull(savedOrder);
    }

    // Mollie can answer a mandate charge with its final status. The webhook then sees no change,
    // so the payment event must come from the charge, and only once across both.
    [Theory]
    [InlineData("paid", typeof(OrderPaymentPaid<string>))]
    [InlineData("failed", typeof(OrderPaymentFailed<string>))]
    public async Task CreateAsync_AFinalStatusAtCreationIsReportedOnce(string status, Type expected)
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_final", status));
        _mollieClient.GetPaymentAsync("tr_final", Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_final", status));

        await new ChargeBuilder<string>(_db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 9.99m)
            .CreateAsync();
        await new WebhookService<string>(_db, _mollieClient, _dispatcher, Options.Create(_options),
                NullLogger<WebhookService<string>>.Instance, TimeProvider.System)
            .HandlePaymentAsync("tr_final");

        Assert.Single(_dispatcher.ReceivedCalls(),
            c => c.GetArguments()[0]?.GetType() == expected);
    }

    // --- A repeated charge and a throwing handler --------------------------------------------

    /// <summary>The library's fake Mollie: a repeated Idempotency-Key returns the first payment.</summary>
    private readonly FakeMollieClient _fake = new();

    private async Task<ChargeBuilder<string>> FakeCharge(decimal amount = 9.99m)
    {
        _options.WebhookUrl = "https://example.test/cashier/webhook";
        var customer = (await _fake.CreateCustomerAsync("u")).Id;
        _fakeOwner ??= new TestBillable("user-1", customer, _fake.AddMandate(customer));
        return new ChargeBuilder<string>(_db, _fake, _dispatcher, _options, _fakeOwner, amount);
    }

    private TestBillable? _fakeOwner;

    [Fact]
    public async Task CreateAsync_RepeatedWithTheSameKey_ChargesOnceAndReturnsTheFirstCharge()
    {
        var first = await (await FakeCharge()).WithIdempotencyKey("order-1").CreateAsync();
        var again = await (await FakeCharge()).WithIdempotencyKey("order-1").CreateAsync();

        Assert.Single(_fake.Payments);
        Assert.Equal(first.Payment.Id, again.Payment.Id);
        Assert.Equal(first.Order.Id, again.Order.Id);
        Assert.Single(_db.Payments);
        Assert.Single(_db.Orders);
        await _dispatcher.Received(1).DispatchAsync(Arg.Any<OrderCreated<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateAsync_TheSameKeyForAnotherAmount_IsAnotherCharge()
    {
        await (await FakeCharge(9.99m)).WithIdempotencyKey("order-1").CreateAsync();
        await (await FakeCharge(19.99m)).WithIdempotencyKey("order-1").CreateAsync();

        Assert.Equal(2, _fake.Payments.Count);
        Assert.Equal(2, _db.Payments.Count());
    }

    [Fact]
    public async Task CreateAsync_WithoutAKey_ChargesEachTime()
    {
        await (await FakeCharge()).CreateAsync();
        await (await FakeCharge()).CreateAsync();

        Assert.Equal(2, _fake.Payments.Count);
        Assert.Equal(2, _db.Payments.Count());
    }

    [Fact]
    public async Task CreateAsync_AHandlerThrowingAfterTheCharge_DoesNotThrow_AndTheEventFollowsLater()
    {
        _dispatcher.DispatchAsync(Arg.Any<OrderCreated<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("handler down")));

        var result = await (await FakeCharge()).WithIdempotencyKey("order-1").CreateAsync();

        Assert.Single(_fake.Payments);
        var waiting = Assert.Single(_db.OutboxEvents.AsNoTracking(), e => e.DispatchedAt == null);
        Assert.Equal($"OrderCreated:{result.Order.Id}", waiting.DedupKey);
        Assert.Equal(1, waiting.Attempts);

        _dispatcher.DispatchAsync(Arg.Any<OrderCreated<string>>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var later = new LaterClock(DateTimeOffset.UtcNow.AddHours(2));
        Assert.Equal(1, await new OutboxService<string>(_db, _dispatcher, Options.Create(_options),
            NullLogger<OutboxService<string>>.Instance, later).ProcessAsync());
        Assert.All(_db.OutboxEvents.AsNoTracking(), e => Assert.NotNull(e.DispatchedAt));
        await _dispatcher.Received(2).DispatchAsync(
            Arg.Is<OrderCreated<string>>(e => e.OrderId == result.Order.Id), Arg.Any<CancellationToken>());
    }

    /// <summary>Before the first save, records the same Mollie payment through another context.</summary>
    private sealed class ConcurrentRepeat(Func<CashierDbContext<string>> other) : SaveChangesInterceptor
    {
        public long? WinnerPaymentId { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var mine = eventData.Context!.ChangeTracker.Entries<Payment<string>>()
                .FirstOrDefault(e => e.State == EntityState.Added)?.Entity;
            if (WinnerPaymentId is null && mine is not null)
            {
                await using var db = other();
                var payment = new Payment<string>
                {
                    OwnerId = mine.OwnerId, MolliePaymentId = mine.MolliePaymentId, Status = mine.Status,
                    Amount = mine.Amount, Currency = mine.Currency,
                };
                db.Payments.Add(payment);
                db.Orders.Add(new Order<string> { OwnerId = mine.OwnerId, MolliePaymentId = mine.MolliePaymentId });
                await db.SaveChangesAsync(cancellationToken);
                WinnerPaymentId = payment.Id;
            }

            return result;
        }
    }

    [RequiresPostgresFact]
    public async Task CreateAsync_AConcurrentRepeatRecordedFirst_IsReturnedInsteadOfThrowing_Postgres()
    {
        await using var pg = await PostgresTestServer.CreateAsync<string>();
        var repeat = new ConcurrentRepeat(() => pg.NewContext());
        await using var db = pg.NewContext([repeat]);
        _options.WebhookUrl = "https://example.test/cashier/webhook";
        var customer = (await _fake.CreateCustomerAsync("u")).Id;
        var owner = new TestBillable("user-1", customer, _fake.AddMandate(customer));

        var result = await new ChargeBuilder<string>(db, _fake, _dispatcher, _options, owner, 9.99m)
            .WithIdempotencyKey("order-1").CreateAsync();

        Assert.NotNull(repeat.WinnerPaymentId);
        Assert.Equal(repeat.WinnerPaymentId, result.Payment.Id);
        await using var check = pg.NewContext();
        Assert.Single(check.Payments);
        Assert.Single(check.Orders);
    }

    /// <summary>An own implementation written before <c>WithIdempotencyKey</c> existed.</summary>
    private sealed class OlderBuilder : IChargeBuilder<string>
    {
        public IChargeBuilder<string> WithDescription(string description) => this;
        public IChargeBuilder<string> WithMetadata(Dictionary<string, string> metadata) => this;
        public Task<ChargeResult<string>> CreateAsync(CancellationToken ct = default) => throw new NotImplementedException();
    }

    [Fact]
    public void AnOwnBuilderWithoutTheKeyCompiles_AndRefusesAKeyLoudly()
    {
        IChargeBuilder<string> builder = new OlderBuilder();
        Assert.Throws<NotSupportedException>(() => builder.WithIdempotencyKey("order-1"));
    }

    private sealed class LaterClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task CreateAsync_DispatchesOrderCreatedEvent()
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_event", "pending"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 9.99m);

        var result = await builder.CreateAsync();

        await _dispatcher.Received(1).DispatchAsync(
            Arg.Is<OrderCreated<string>>(e =>
                e.OrderId == result.Order.Id && e.OwnerId == "user-1"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WithDescription_SetsDescription()
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Is("Pro upgrade"), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_desc", "pending"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 9.99m);

        var result = await builder.WithDescription("Pro upgrade").CreateAsync();

        await _mollieClient.Received(1).CreateRecurringPaymentAsync(
            "cst_test", "mdt_test", 9.99m, "EUR", "Pro upgrade", "/cashier/webhook",
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Constructor_ThrowsOnZeroAmount()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChargeBuilder<string>(
                _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 0m));
    }

    [Fact]
    public void Constructor_ThrowsOnNegativeAmount()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ChargeBuilder<string>(
                _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, -5m));
    }

    [Fact]
    public void Constructor_ThrowsOnNullOwner()
    {
        Assert.Throws<ArgumentNullException>(() =>
            new ChargeBuilder<string>(
                _db, _mollieClient, _dispatcher, _options, null!, 10m));
    }

    [Fact]
    public async Task CreateAsync_PersistsPaymentRecord()
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_persist", "pending"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 12.50m);

        var result = await builder.CreateAsync();

        var savedPayment = await _db.Payments.FindAsync(result.Payment.Id);
        Assert.NotNull(savedPayment);
        Assert.Equal("tr_persist", savedPayment.MolliePaymentId);
        Assert.Equal(12.50m, savedPayment.Amount);
        Assert.Equal("EUR", savedPayment.Currency);
        Assert.Equal("user-1", savedPayment.OwnerId);
    }

    [Fact]
    public async Task CreateAsync_WithoutMandate_CreatesCustomerIfMissing()
    {
        var ownerNoCustomer = new TestBillable("user-3"); // no MollieCustomerId, no mandate
        var mockCustomer = Substitute.For<Mollie.Api.Models.Customer.Response.CustomerResponse>();
        mockCustomer.Id = "cst_new";

        _mollieClient.CreateCustomerAsync(
            Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(mockCustomer);

        _mollieClient.CreateFirstPaymentAsync(
            Arg.Any<string>(), Arg.Any<decimal>(), Arg.Any<string>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_newcust", "open", "https://checkout.mollie.com/new"));

        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, ownerNoCustomer, 5.00m);

        var result = await builder.CreateAsync();

        Assert.Equal("cst_new", ownerNoCustomer.MollieCustomerId);
        Assert.True(result.RequiresAction);
    }

    [Fact]
    public async Task WithMetadata_SetsMetadata()
    {
        _mollieClient.CreateRecurringPaymentAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<decimal>(),
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
            Arg.Any<IReadOnlyDictionary<string, string>?>(), Arg.Any<CancellationToken>())
            .Returns(CreateMockPaymentResponse("tr_meta", "pending"));

        var metadata = new Dictionary<string, string> { { "product", "lifetime-pass" } };
        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 49.99m);

        // WithMetadata should return the builder for fluent chaining
        var result = builder.WithMetadata(metadata);
        Assert.IsAssignableFrom<IChargeBuilder<string>>(result);
    }

    [Fact]
    public void WithMetadata_RefusesTheKeyTheManagedEngineFindsItsChargesBy()
    {
        // A one-off charge carrying an item's reference would be recorded as that item's cycle
        // charge after an interrupted pass, and the cycle would never be billed.
        var builder = new ChargeBuilder<string>(
            _db, _mollieClient, _dispatcher, _options, _ownerWithMandate, 49.99m);

        var ex = Assert.Throws<ArgumentException>(() => builder.WithMetadata(
            new Dictionary<string, string> { [ManagedBillingEngine<string>.ChargeMetadataKey] = "7-1" }));
        Assert.Contains("reserved", ex.Message, StringComparison.Ordinal);
    }

    public void Dispose() => _db.Dispose();
}
