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
using Microsoft.Extensions.Options;
using Mollie.Api.Models.Refund.Response;
using NSubstitute;

namespace CashierMollie.Tests.Services;

/// <summary>
/// The process dies at each point of a refund; a second run must find the same refund and Mollie
/// must have paid once. A "death" is a save or a Mollie call that throws; the second run uses a
/// new context, so only the database carries over. SQLite, and the FakeMollieClient.
/// </summary>
public sealed class RefundRecoveryTests : IDisposable
{
    private sealed class Died : Exception;

    /// <summary>Throws instead of the first save that matches, or right after it.</summary>
    private sealed class Death(Func<DbContext, bool> at, bool afterSave = false) : SaveChangesInterceptor
    {
        private bool _armed;
        private bool _done;

        public bool Happened => _done;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done && at(eventData.Context!))
            {
                if (!afterSave)
                {
                    _done = true;
                    throw new Died();
                }

                _armed = true;
            }

            return ValueTask.FromResult(result);
        }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (_armed && !_done)
            {
                _done = true;
                throw new Died();
            }

            return ValueTask.FromResult(result);
        }
    }

    private enum Dies { Never, BeforeMollie, AfterMollie }

    private readonly SqliteTestDatabase<string> _database = new();
    private readonly FakeMollieClient _fake = new();
    private readonly IMollieClientService _mollie = Substitute.For<IMollieClientService>();
    private readonly ICashierEventDispatcher _events = Substitute.For<ICashierEventDispatcher>();
    private readonly CashierMollieOptions _options = new() { Currency = "EUR", WebhookUrl = "https://example.test/hook" };
    private Dies _dies = Dies.Never;
    private Func<Task>? _whileSending;
    private Func<Task>? _whileAskingStatus;
    private Exception? _rejects;
    private Func<Task>? _afterSending;

    /// <summary>Runs something else right before the first save that matches.</summary>
    private sealed class Meanwhile(Func<DbContext, bool> at, Func<Task> run) : SaveChangesInterceptor
    {
        private bool _done;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!_done && at(eventData.Context!))
            {
                _done = true;
                await run();
            }

            return result;
        }
    }

    private static bool ChangesARefund(DbContext db) =>
        db.ChangeTracker.Entries<Refund<string>>().Any(e => e.State == EntityState.Modified);

    private WebhookService<string> Webhook(CashierDbContext<string> db) =>
        new(db, _mollie, _events, Options.Create(_options), NullLogger<WebhookService<string>>.Instance);
    private int _creates;

    public RefundRecoveryTests()
    {
        _mollie.GetPaymentAsync(default!, default).ReturnsForAnyArgs(c => _fake.GetPaymentAsync(c.ArgAt<string>(0)));
        _mollie.ListRefundsAsync(default!, default).ReturnsForAnyArgs(c => _fake.ListRefundsAsync(c.ArgAt<string>(0)));
        _mollie.GetRefundAsync(default!, default!, default).ReturnsForAnyArgs(async c =>
        {
            var found = await _fake.GetRefundAsync(c.ArgAt<string>(0), c.ArgAt<string>(1));
            if (_whileAskingStatus is { } hook)
            {
                _whileAskingStatus = null;
                await hook();
            }

            return found;
        });
        _mollie.CreateRefundAsync(default!, default, default!, default, default, default).ReturnsForAnyArgs(async c =>
        {
            _creates++;
            if (_whileSending is { } hook)
            {
                _whileSending = null;
                await hook();
            }

            if (_rejects is { } rejection)
                throw rejection;
            if (_dies == Dies.BeforeMollie)
                throw new HttpRequestException("died before the request left");
            var made = await _fake.CreateRefundAsync(c.ArgAt<string>(0), c.ArgAt<decimal>(1), c.ArgAt<string>(2),
                c.ArgAt<string?>(3), c.ArgAt<IReadOnlyDictionary<string, string>?>(4));
            if (_afterSending is { } then)
            {
                _afterSending = null;
                await then();
            }

            if (_dies == Dies.AfterMollie)
                throw new HttpRequestException("died before the answer arrived");
            return made;
        });
    }

    public void Dispose() => _database.Dispose();

    private CashierDbContext<string> Db(params IInterceptor[] interceptors)
    {
        using var shared = _database.NewContext();
        return new CashierDbContext<string>(new DbContextOptionsBuilder<CashierDbContext<string>>()
            .UseSqlite(shared.Database.GetDbConnection()).AddInterceptors(interceptors).Options);
    }

    private RefundService<string> Service(CashierDbContext<string> db) =>
        new(db, _mollie, _events, Options.Create(_options), NullLogger<RefundService<string>>.Instance);

    private async Task<Payment<string>> PaidPayment(decimal amount = 10m, long? subscriptionId = null)
    {
        var customer = await _fake.CreateCustomerAsync("u1");
        var made = await _fake.CreateRecurringPaymentAsync(customer.Id, _fake.AddMandate(customer.Id), amount,
            "EUR", "x", "https://example.test/hook");
        _fake.SetPaymentStatus(made.Id, "paid");
        using var db = Db();
        var payment = new Payment<string>
        {
            OwnerId = "u1", SubscriptionId = subscriptionId, MolliePaymentId = made.Id, Status = "paid",
            Amount = amount, Currency = "EUR", AmountNet = Math.Round(amount / 1.19m, 2), TaxRatePercent = 19m,
            PaidAt = DateTimeOffset.UtcNow.AddDays(-10),
        };
        db.Payments.Add(payment);
        await db.SaveChangesAsync();
        return payment;
    }

    private async Task<Refund<string>> Refund(Payment<string> payment, string key = "order-1", decimal amount = 4m,
        params IInterceptor[] interceptors)
    {
        using var db = Db(interceptors);
        var row = await db.Payments.SingleAsync(p => p.Id == payment.Id);
        return await Service(db).RefundAsync(row, key, amount);
    }

    /// <summary>Lets the time pass after which a request may be sent again.</summary>
    private async Task Later(TimeSpan? by = null)
    {
        using var db = Db();
        foreach (var request in await db.RefundRequests.ToListAsync())
        {
            var span = by ?? TimeSpan.FromMinutes(6);
            request.CreatedAt -= span;
            if (request.SentAt is { } sent)
                request.SentAt = sent - span;
        }

        await db.SaveChangesAsync();
    }

    private async Task<int> Resume()
    {
        using var db = Db();
        return await Service(db).ResumePendingAsync();
    }

    private async Task AssertPaidOnce(Payment<string> payment, decimal amount = 4m)
    {
        var atMollie = Assert.Single(await _fake.ListRefundsAsync(payment.MolliePaymentId));
        using var db = Db();
        var recorded = Assert.Single(await db.Refunds.ToListAsync());
        Assert.Equal(atMollie.Id, recorded.MollieRefundId);
        Assert.Equal(amount, (await db.Payments.SingleAsync(p => p.Id == payment.Id)).AmountRefunded);
        Assert.Equal(recorded.MollieRefundId, Assert.Single(await db.RefundRequests.ToListAsync()).MollieRefundId);
    }

    private static bool Adds<T>(DbContext db) where T : class =>
        db.ChangeTracker.Entries<T>().Any(e => e.State == EntityState.Added);

    private static bool Claims(DbContext db) => db.ChangeTracker.Entries<RefundRequest<string>>()
        .Any(e => e.State == EntityState.Modified && e.Property(r => r.SentAt).IsModified);

    // ── The abort points of one refund, in the order they happen ──

    [Fact]
    public async Task Dies_BeforeTheRequestIsStored()
    {
        var payment = await PaidPayment();
        var death = new Death(Adds<RefundRequest<string>>);
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(payment, interceptors: death));
        Assert.True(death.Happened);

        await Refund(payment);

        await AssertPaidOnce(payment);
    }

    [Theory]
    [InlineData(true)]  // the caller repeats
    [InlineData(false)] // the recovery job does it
    public async Task Dies_AfterTheRequestIsStored_BeforeItIsClaimed(bool caller)
    {
        var payment = await PaidPayment();
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(payment, interceptors: new Death(Claims)));
        Assert.Equal(0, _creates);
        await Later();

        if (caller)
            await Refund(payment);
        else
            Assert.Equal(1, await Resume());

        await AssertPaidOnce(payment);
    }

    [Fact]
    public async Task Dies_AfterTheClaim_BeforeMollieIsCalled()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        await Later();

        // Whether the request is still on its way cannot be known: it is not sent a second time.
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        await Later(TimeSpan.FromDays(1));
        Assert.Equal(0, await Resume());

        Assert.Equal(1, _creates);
        Assert.Empty(await _fake.ListRefundsAsync(payment.MolliePaymentId));
        await _events.Received(1).DispatchAsync(Arg.Any<RefundUnresolved<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // Mollie has dropped the Idempotency-Key: the metadata has to find the refund
    public async Task Dies_AfterMollieAccepted_BeforeTheAnswerIsStored(bool keyExpired)
    {
        var payment = await PaidPayment();
        _dies = Dies.AfterMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        if (keyExpired)
            _fake.ForgetIdempotencyKeys();
        await Later(TimeSpan.FromDays(3));

        await Refund(payment);

        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
    }

    [Fact]
    public async Task Dies_WhileSavingMolliesAnswer()
    {
        var payment = await PaidPayment();
        await Assert.ThrowsAnyAsync<Exception>(
            () => Refund(payment, interceptors: new Death(Adds<Refund<string>>)));
        _fake.ForgetIdempotencyKeys();
        await Later();

        Assert.Equal(1, await Resume());

        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
    }

    [Fact]
    public async Task Dies_AfterTheRefundIsStored_BeforeTheEventIsDelivered()
    {
        var payment = await PaidPayment();
        var death = new Death(Adds<Refund<string>>, afterSave: true);
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(payment, interceptors: death));

        await Refund(payment);
        using var db = Db();
        await new OutboxService<string>(db, _events, Options.Create(_options), NullLogger<OutboxService<string>>.Instance, TimeProvider.System)
            .ProcessAsync();

        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
        Assert.Single(await db.OutboxEvents.Where(e => e.DedupKey.StartsWith("RefundInitiated:")).ToListAsync());
    }

    [Fact]
    public async Task Dies_BeforeTheCallerGetsTheResult()
    {
        var payment = await PaidPayment();
        var first = await Refund(payment);
        _fake.ForgetIdempotencyKeys();

        var second = await Refund(payment);

        Assert.Equal(first.MollieRefundId, second.MollieRefundId);
        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
        await _events.Received(1).DispatchAsync(Arg.Any<RefundInitiated<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ASenderFrozenPastTheKeyLifetime_DoesNotPayTwice()
    {
        var payment = await PaidPayment();
        // Frozen between its send check and the request: meanwhile another instance resumes, hours
        // later, and Mollie has dropped the Idempotency-Key when the request finally leaves.
        _whileSending = async () =>
        {
            await Later(TimeSpan.FromHours(2));
            await Resume();
            _fake.ForgetIdempotencyKeys();
        };

        await Refund(payment);

        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
    }

    public static TheoryData<Exception> NothingProcessed => new()
    {
        new FakeMollieException("slow down", 429),
        new FakeMollieException("unauthorized", 401),
        new HttpRequestException(HttpRequestError.ConnectionError),
        new HttpRequestException(HttpRequestError.NameResolutionError),
    };

    [Theory]
    [MemberData(nameof(NothingProcessed), DisableDiscoveryEnumeration = true)]
    public async Task ACallThatCertainlyDidNothing_IsSentLater(Exception rejection)
    {
        var payment = await PaidPayment();
        _rejects = rejection;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _rejects = null;
        await Later();

        Assert.Equal(1, await Resume());

        Assert.Equal(2, _creates);
        await AssertPaidOnce(payment);
    }

    // ── Giving a request up ──

    private async Task<Payment<string>> ReportedRequest()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        await Later(TimeSpan.FromDays(2));
        await Resume();
        return payment;
    }

    private async Task<Refund<string>?> Discard(Payment<string> payment, string key = "order-1")
    {
        using var db = Db();
        return await Service(db).DiscardPendingAsync(payment, key);
    }

    [Fact]
    public async Task ADiscardedRefund_IsReleased_AndItsKeyNeverPaysAgain()
    {
        var payment = await ReportedRequest();

        Assert.Null(await Discard(payment));
        Assert.Null(await Discard(payment));

        using (var db = Db())
            Assert.Equal(0m, (await db.Payments.SingleAsync()).AmountRefunded);
        await Assert.ThrowsAsync<RefundConflictException>(() => Refund(payment));
        await Later();
        Assert.Equal(0, await Resume());
        Assert.Equal(1, _creates);

        await Refund(payment, "order-1-again");

        Assert.Single(await _fake.ListRefundsAsync(payment.MolliePaymentId));
        using var read = Db();
        Assert.Equal(4m, (await read.Payments.SingleAsync()).AmountRefunded);
    }

    [Fact]
    public async Task ARequestNotReportedYet_CannotBeDiscarded()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));

        await Assert.ThrowsAsync<CashierException>(() => Discard(payment));

        using var db = Db();
        Assert.Equal(4m, (await db.Payments.SingleAsync()).AmountRefunded);
    }

    [Fact]
    public async Task Discarding_ARefundMollieHas_RecordsItInstead()
    {
        var payment = await ReportedRequest();
        using (var db = Db())
        {
            var request = await db.RefundRequests.SingleAsync();
            await _fake.CreateRefundAsync(payment.MolliePaymentId, 4m, "EUR", null,
                new Dictionary<string, string> { ["cashier_refund"] = request.Reference });
        }

        Assert.NotNull(await Discard(payment));

        await AssertPaidOnce(payment);
    }

    [Fact]
    public async Task ASendThatArrivesAfterItsRequestWasDiscarded_IsBookedAgain()
    {
        var payment = await PaidPayment();
        _whileSending = async () =>
        {
            await Later(TimeSpan.FromDays(2));
            await Resume();
            Assert.Null(await Discard(payment));
        };

        await Refund(payment);

        await AssertPaidOnce(payment);
    }

    // ── A recorded refund that fails afterwards ──

    private async Task FailAtMollie(Payment<string> payment, string status = "failed")
    {
        (await _fake.ListRefundsAsync(payment.MolliePaymentId))[0].Status = status;
        (await _fake.GetPaymentAsync(payment.MolliePaymentId)).AmountRefunded = null;
    }

    private async Task AssertReleasedOnce(string status)
    {
        using var db = Db();
        Assert.Equal(0m, (await db.Payments.SingleAsync()).AmountRefunded);
        Assert.Equal(status, (await db.Refunds.SingleAsync()).Status);
        await _events.Received(1).DispatchAsync(Arg.Any<RefundFailed<string>>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("canceled")]
    public async Task ARefundThatFailsAfterItWasRecorded_IsReleasedByTheJob(string status)
    {
        var payment = await PaidPayment();
        await Refund(payment);
        await FailAtMollie(payment, status);

        await Resume();
        await Resume();

        await AssertReleasedOnce(status);
    }

    [Fact]
    public async Task TwoInstancesSeeingTheFailure_ReleaseItOnce()
    {
        var payment = await PaidPayment();
        await Refund(payment);
        await FailAtMollie(payment);
        _whileAskingStatus = async () => await Resume();

        await Resume();

        await AssertReleasedOnce("failed");
    }

    [Fact]
    public async Task TheWebhook_ReleasesAFailedRefund()
    {
        var payment = await PaidPayment();
        await Refund(payment);
        await FailAtMollie(payment);
        using var db = Db();
        var webhook = new WebhookService<string>(db, _mollie, _events, Options.Create(_options),
            NullLogger<WebhookService<string>>.Instance);

        await webhook.HandlePaymentAsync(payment.MolliePaymentId);

        await AssertReleasedOnce("failed");
        await _events.DidNotReceive().DispatchAsync(Arg.Any<ExternalRefundReceived<string>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ALostRelease_DoesNotReportTheFailureAgain()
    {
        var payment = await PaidPayment();
        await Refund(payment);
        await FailAtMollie(payment);
        using var db = Db(new Meanwhile(ChangesARefund, async () => await Resume()));

        await Webhook(db).HandlePaymentAsync(payment.MolliePaymentId);

        await AssertReleasedOnce("failed");
    }

    [Fact]
    public async Task AReleaseDuringTheWebhook_IsNotBookedBackAsAnOutsideRefund()
    {
        var payment = await PaidPayment();
        await Refund(payment);
        var copy = typeof(object).GetMethod("MemberwiseClone",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        int reads = 0;
        _mollie.GetPaymentAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async c =>
        {
            var answer = await _fake.GetPaymentAsync(c.ArgAt<string>(0));
            if (++reads > 1)
                return answer;
            var stale = (Mollie.Api.Models.Payment.Response.PaymentResponse)copy.Invoke(answer, null)!;
            await FailAtMollie(payment);
            await Resume();
            return stale;
        });
        using var db = Db();

        await Webhook(db).HandlePaymentAsync(payment.MolliePaymentId);

        await AssertReleasedOnce("failed");
        await _events.DidNotReceive().DispatchAsync(Arg.Any<ExternalRefundReceived<string>>(),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ADiscardedRefundTheWebhookAlreadyBooked_IsNotBookedTwice()
    {
        var payment = await PaidPayment();
        _whileSending = async () =>
        {
            await Later(TimeSpan.FromDays(2));
            await Resume();
            Assert.Null(await Discard(payment));
        };
        _afterSending = async () =>
        {
            using var db = Db();
            await Webhook(db).HandlePaymentAsync(payment.MolliePaymentId);
        };

        await Refund(payment);

        await AssertPaidOnce(payment);
    }

    [Fact]
    public async Task AReleaseThatDiesBeforeItsSave_LeavesNothingForALaterSave()
    {
        var payment = await PaidPayment();
        await Refund(payment);
        await FailAtMollie(payment);
        using var db = Db(new Death(ChangesARefund));

        await Assert.ThrowsAsync<Died>(() => Service(db).ResumePendingAsync());
        await db.SaveChangesAsync();

        using var read = Db();
        Assert.Equal("pending", (await read.Refunds.SingleAsync()).Status);
        Assert.Equal(4m, (await read.Payments.SingleAsync()).AmountRefunded);
        Assert.Empty(await read.OutboxEvents.Where(e => e.DedupKey.StartsWith("RefundFailed:")).ToListAsync());
    }

    // ── Parallel instances ──

    [Fact]
    public async Task ASecondInstance_WithTheSameKey_DoesNotSend_WhileTheFirstIsSending()
    {
        var payment = await PaidPayment();
        _whileSending = async () =>
        {
            await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
            Assert.Equal(0, await Resume());
        };

        await Refund(payment);

        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
    }

    [Fact]
    public async Task TwoInstancesResumingTheSameRequest_SendItOnce()
    {
        var payment = await PaidPayment();
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(payment, interceptors: new Death(Claims)));
        await Later();
        _whileSending = async () => Assert.Equal(0, await Resume());

        Assert.Equal(1, await Resume());

        Assert.Equal(1, _creates);
        await AssertPaidOnce(payment);
    }

    // ── Money moved by someone else while a request is open ──

    [Fact]
    public async Task ADashboardRefundWhileARequestIsOpen_StopsTheResend_AndIsReportedOnce()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        await _fake.CreateRefundAsync(payment.MolliePaymentId, 4m, "EUR");
        await Later();

        Assert.Equal(0, await Resume());
        Assert.Equal(0, await Resume());

        Assert.Equal(1, _creates);
        await _events.Received(1).DispatchAsync(Arg.Any<RefundUnresolved<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TheWebhook_DoesNotCountAnOpenRequestAway()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        await _fake.CreateRefundAsync(payment.MolliePaymentId, 3m, "EUR");

        using var db = Db();
        var webhook = new WebhookService<string>(db, _fake, _events, Options.Create(_options),
            NullLogger<WebhookService<string>>.Instance);
        await webhook.HandlePaymentAsync(payment.MolliePaymentId);
        await webhook.HandlePaymentAsync(payment.MolliePaymentId);

        Assert.Equal(7m, (await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).AmountRefunded);
        await _events.Received(1).DispatchAsync(
            Arg.Is<ExternalRefundReceived<string>>(e => e.Amount == 3m), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ARequestTooOldToResend_StaysBooked_AndNothingIsSent()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        await Later(TimeSpan.FromDays(2));

        Assert.Equal(0, await Resume());

        Assert.Equal(1, _creates);
        using var db = Db();
        Assert.Equal(4m, (await db.Payments.SingleAsync()).AmountRefunded);
        await _events.Received(1).DispatchAsync(Arg.Any<RefundUnresolved<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AFailedRefundFoundLater_ReleasesTheBooking_AndSaysSo()
    {
        var payment = await PaidPayment();
        _dies = Dies.AfterMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        (await _fake.ListRefundsAsync(payment.MolliePaymentId))[0].Status = "failed";
        await Later();

        Assert.Equal(1, await Resume());

        using var db = Db();
        Assert.Equal(0m, (await db.Payments.SingleAsync()).AmountRefunded);
        Assert.Equal("failed", (await db.Refunds.SingleAsync()).Status);
        await _events.Received(1).DispatchAsync(Arg.Any<RefundFailed<string>>(), Arg.Any<CancellationToken>());
    }

    // ── Refusals ──

    [Fact]
    public async Task ARefusalOfTheFirstSend_RemovesTheRequest()
    {
        var payment = await PaidPayment();
        _fake.SetPaymentStatus(payment.MolliePaymentId, "open");

        await Assert.ThrowsAsync<FakeMollieException>(() => Refund(payment));

        using var db = Db();
        Assert.Empty(await db.RefundRequests.ToListAsync());
        Assert.Equal(0m, (await db.Payments.SingleAsync()).AmountRefunded);
    }

    [Fact]
    public async Task TheSameKeyForAnotherAmount_IsRefused()
    {
        var payment = await PaidPayment();
        await Refund(payment);

        await Assert.ThrowsAsync<RefundConflictException>(() => Refund(payment, amount: 5m));
        await Assert.ThrowsAsync<ArgumentException>(() => Refund(payment, key: "cashier:mine"));
    }

    // ── Races and failed saves ──

    [Fact]
    public async Task ARequestRemovedWhileTheJobRuns_IsNotSent()
    {
        var first = await PaidPayment();
        var second = await PaidPayment();
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(first, interceptors: new Death(Claims)));
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(second, interceptors: new Death(Claims)));
        await Later();
        _whileSending = async () =>
        {
            using var db = Db();
            db.RefundRequests.Remove(await db.RefundRequests.SingleAsync(r => r.PaymentId == second.Id));
            await db.SaveChangesAsync();
        };

        await Resume();

        Assert.Equal(1, _creates);
        Assert.Empty(await _fake.ListRefundsAsync(second.MolliePaymentId));
    }

    [Fact]
    public async Task AReportedRequest_IsNeverSentAgain()
    {
        var payment = await PaidPayment();
        _dies = Dies.BeforeMollie;
        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment));
        _dies = Dies.Never;
        await _fake.CreateRefundAsync(payment.MolliePaymentId, 4m, "EUR"); // in the dashboard
        await Later();
        await Resume();
        using (var db = Db()) // the webhook books the dashboard refund
        {
            (await db.Payments.SingleAsync()).AmountRefunded += 4m;
            await db.SaveChangesAsync();
        }

        await Later();
        await Resume();

        Assert.Equal(1, _creates);
    }

    [Fact]
    public async Task ARefusalOfTheFirstSendByTheJob_IsReported()
    {
        var payment = await PaidPayment();
        await Assert.ThrowsAnyAsync<Exception>(() => Refund(payment, interceptors: new Death(Claims)));
        _fake.SetPaymentStatus(payment.MolliePaymentId, "open");
        await Later();

        await Resume();

        using var db = Db();
        Assert.Empty(await db.RefundRequests.ToListAsync());
        Assert.Equal(0m, (await db.Payments.SingleAsync()).AmountRefunded);
        Assert.Contains(await db.OutboxEvents.ToListAsync(), e => e.DedupKey.StartsWith("RefundFailed:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusalThatCannotBeStored_IsReportedAsPending()
    {
        var payment = await PaidPayment();
        _fake.SetPaymentStatus(payment.MolliePaymentId, "open");

        await Assert.ThrowsAsync<RefundPendingException>(() => Refund(payment,
            interceptors: new Death(c => c.ChangeTracker.Entries<RefundRequest<string>>()
                .Any(e => e.State == EntityState.Deleted))));
    }

    [Fact]
    public async Task AFailedCreate_LeavesNothingForALaterSave()
    {
        var payment = await PaidPayment();
        using var db = Db(new Death(Adds<RefundRequest<string>>));
        var row = await db.Payments.SingleAsync();
        await Assert.ThrowsAnyAsync<Exception>(() => Service(db).RefundAsync(row, "order-1", 4m));

        await db.SaveChangesAsync();

        using var check = Db();
        Assert.Empty(await check.RefundRequests.ToListAsync());
        Assert.Equal(0m, (await check.Payments.SingleAsync()).AmountRefunded);
    }

    [Fact]
    public async Task EarlyEnd_AFailedSave_LeavesNoEndForALaterSave()
    {
        var (subscription, _) = await PaidSubscription();
        using var db = Db(new Death(Adds<RefundRequest<string>>));
        var tracked = await db.Subscriptions.SingleAsync(s => s.Id == subscription.Id);
        await Assert.ThrowsAnyAsync<Exception>(() => Engine(db).CancelImmediatelyWithRefundAsync(tracked));

        await db.SaveChangesAsync();

        using var check = Db();
        var stored = await check.Subscriptions.SingleAsync();
        Assert.Equal(SubscriptionStatus.Active, stored.Status);
        Assert.Null(stored.EndsAt);
    }

    [Fact]
    public async Task EarlyEnd_RepeatedAfterMollieAlreadyStopped_Completes()
    {
        var (subscription, payment) = await PaidSubscription();
        var customer = await _fake.CreateCustomerAsync("u1");
        _fake.AddMandate(customer.Id);
        var registered = await _fake.CreateSubscriptionAsync(customer.Id, 11.89m, "EUR", "1 month", "pro",
            "https://example.test/hook");
        using (var db = Db())
        {
            var row = await db.Subscriptions.SingleAsync();
            row.MollieCustomerId = customer.Id;
            row.MollieSubscriptionId = registered.Id;
            await db.SaveChangesAsync();
        }

        await _fake.CancelSubscriptionAsync(customer.Id, registered.Id); // the run that died

        var result = await EndEarly(subscription.Id);

        await AssertPaidOnce(payment, result.RefundedGross);
    }

    // ── The refunds the engine makes itself ──

    private MollieBillingEngine<string> Engine(CashierDbContext<string> db) =>
        new(db, _fake, _events, Options.Create(_options),
            new CouponService<string>(db, Substitute.For<ICouponRepository>(), _events),
            new FakePlanPriceResolver<string>().With("pro", 9.99m).With("team", 19.99m), Service(db),
            NullLogger<MollieBillingEngine<string>>.Instance);

    private async Task<(Subscription<string> Subscription, Payment<string> Payment)> PaidSubscription()
    {
        using var db = Db();
        var subscription = new Subscription<string>
        {
            OwnerId = "u1", Name = "pro", Plan = "pro", Status = SubscriptionStatus.Active, PriceNet = 9.99m,
            TaxRatePercent = 19m, CycleStartedAt = DateTimeOffset.UtcNow.AddDays(-10), CycleValueNet = 9.99m,
        };
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();
        return (subscription, await PaidPayment(11.89m, subscription.Id));
    }

    private async Task<EarlyEndResult> EndEarly(long subscriptionId, params IInterceptor[] interceptors)
    {
        using var db = Db(interceptors);
        return await Engine(db).CancelImmediatelyWithRefundAsync(
            await db.Subscriptions.SingleAsync(s => s.Id == subscriptionId));
    }

    [Fact]
    public async Task EarlyEnd_DiesBeforeTheEndIsSaved_RefundsOnceWhenRepeated()
    {
        var (subscription, payment) = await PaidSubscription();
        await Assert.ThrowsAnyAsync<Exception>(
            () => EndEarly(subscription.Id, new Death(Adds<RefundRequest<string>>)));
        using (var check = Db())
            Assert.Equal(0m, (await check.Payments.SingleAsync()).AmountRefunded);

        var result = await EndEarly(subscription.Id);

        await AssertPaidOnce(payment, result.RefundedGross);
    }

    [Fact]
    public async Task EarlyEnd_DiesBeforeTheRefundIsSent_TheJobSendsIt()
    {
        var (subscription, payment) = await PaidSubscription();
        var result = await EndEarly(subscription.Id, new Death(Claims));
        Assert.Equal(0m, result.RefundedGross);
        Assert.Equal(0m, result.UnrefundedNet);
        Assert.True(result.PendingGross > 0m);
        await Later();

        Assert.Equal(1, await Resume());

        await AssertPaidOnce(payment, result.PendingGross);
    }

    [Fact]
    public async Task EarlyEnd_DiesAfterMollieAccepted_TheJobRecordsTheSameRefund()
    {
        var (subscription, payment) = await PaidSubscription();
        _fake.ForgetIdempotencyKeys();
        using (var db = Db())
        {
            var engine = new MollieBillingEngine<string>(db, _fake, _events, Options.Create(_options),
                new CouponService<string>(db, Substitute.For<ICouponRepository>(), _events),
                new FakePlanPriceResolver<string>(), Service(db), NullLogger<MollieBillingEngine<string>>.Instance);
            _dies = Dies.AfterMollie;
            var result = await engine.CancelImmediatelyWithRefundAsync(await db.Subscriptions.SingleAsync());
            Assert.True(result.PendingGross > 0m);
        }

        _dies = Dies.Never;
        _fake.ForgetIdempotencyKeys();
        await Later();
        Assert.Equal(1, await Resume());

        Assert.Equal(1, _creates);
        using var after = Db();
        await AssertPaidOnce(payment, (await after.Refunds.SingleAsync()).Amount);
    }

    [Fact]
    public async Task Upgrade_DiesBeforeTheSurplusIsSent_TheJobSendsItOnce()
    {
        var (subscription, payment) = await PaidSubscription();
        _options.Outbox.Enabled = true;
        var customer = await _fake.CreateCustomerAsync("u1");
        var owner = new TestBillable("u1", customer.Id, _fake.AddMandate(customer.Id));

        UpgradeResult<string> result;
        using (var db = Db(new Death(Claims)))
        {
            result = await Engine(db).UpgradeAsync(owner, "team", "team",
                [await db.Subscriptions.SingleAsync()], new UpgradeOptions { OffsetCredit = false });
        }

        Assert.True(result.PendingGross > 0m);
        Assert.Equal(0m, result.UnrefundedNet);
        await Later();
        Assert.Equal(1, await Resume());

        await AssertPaidOnce(payment, result.PendingGross);
    }
}
