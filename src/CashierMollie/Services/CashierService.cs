using CashierMollie.Data;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Main entry point for subscription management. Thin coordinator that delegates
/// lifecycle operations (create, cancel, resume, swap) to <see cref="IBillingEngine{TKey}"/>
/// and keeps status checks / query methods locally.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public class CashierService<TKey> : ICashierService<TKey> where TKey : IEquatable<TKey>
{
    private readonly CashierDbContext<TKey> _db;
    private readonly IBillingEngine<TKey> _engine;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly CashierMollieOptions _options;
    private readonly ILogger<CashierService<TKey>> _logger;
    private readonly TimeProvider _time = TimeProvider.System;

    /// <summary>
    /// Initializes a new instance of <see cref="CashierService{TKey}"/>.
    /// </summary>
    /// <param name="db">The CashierMollie database context.</param>
    /// <param name="engine">The billing engine used for subscription lifecycle operations.</param>
    /// <param name="mollieClient">The Mollie API client facade.</param>
    /// <param name="eventDispatcher">The event dispatcher for lifecycle events.</param>
    /// <param name="options">CashierMollie configuration options.</param>
    /// <param name="logger">The logger instance.</param>
    public CashierService(
        CashierDbContext<TKey> db,
        IBillingEngine<TKey> engine,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ILogger<CashierService<TKey>> logger)
    {
        _db = db;
        _engine = engine;
        _mollieClient = mollieClient;
        _eventDispatcher = eventDispatcher;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// As the constructor without it, with the clock of the subscription lifecycle and the
    /// dunning schedule: billing cycles, trials, grace periods, cancellations and <c>HasAccess</c>.
    /// </summary>
    public CashierService(
        CashierDbContext<TKey> db,
        IBillingEngine<TKey> engine,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ILogger<CashierService<TKey>> logger,
        TimeProvider time)
        : this(db, engine, mollieClient, eventDispatcher, options, logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public bool HasAccess(Subscription<TKey> subscription) =>
        DunningPolicy.HasAccess(subscription, _options.Dunning, _time.GetUtcNow());

    /// <inheritdoc />
    public ISubscriptionBuilder<TKey> NewSubscription(IBillable<TKey> owner, string name, string plan)
        => new SubscriptionBuilder<TKey>(_db, _engine, _mollieClient, _eventDispatcher, _options, owner, name, plan);

    /// <inheritdoc />
    public async Task CancelAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetCancellableSubscriptionOrThrow(owner, name, ct);
        await _engine.CancelSubscriptionAsync(sub, immediately: false, ct);
    }

    /// <inheritdoc />
    public async Task CancelImmediatelyAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetCancellableSubscriptionOrThrow(owner, name, ct);
        await _engine.CancelSubscriptionAsync(sub, immediately: true, ct);
    }

    /// <inheritdoc />
    public async Task ResumeAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetSubscriptionOrThrow(owner, name, ct);

        if (!sub.OnGracePeriod(_time.GetUtcNow()))
            throw new CashierException("Cannot resume a subscription that is not on a grace period.");

        await _engine.ResumeSubscriptionAsync(sub, ct);
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> SwapAsync(IBillable<TKey> owner, string name, string newPlan,
        SwapOptions? options = null, CancellationToken ct = default)
    {
        ProrationSupport.ThrowIfRequested(options?.Prorate == true);

        var sub = await GetActiveSubscriptionOrThrow(owner, name, ct);
        return await _engine.SwapPlanAsync(sub, newPlan, options, ct);
    }

    /// <inheritdoc />
    public Task<UpgradeResult<TKey>> UpgradeAsync(IBillable<TKey> owner, string name, string newPlan,
        IReadOnlyCollection<Subscription<TKey>> replaces, UpgradeOptions? options = null,
        CancellationToken ct = default)
        => _engine.UpgradeAsync(owner, name, newPlan, replaces, options, ct);

    /// <inheritdoc />
    public Task<int> RepriceAsync(TKey ownerId, CancellationToken ct = default)
        => _engine.RepriceAsync(ownerId, ct);

    /// <inheritdoc />
    public async Task<OutstandingPaymentResult> PayOutstandingAsync(IBillable<TKey> owner, string name,
        string? redirectUrl = null, CancellationToken ct = default)
    {
        var sub = await GetSubscriptionOrThrow(owner, name, ct);
        return await _engine.PayOutstandingAsync(owner, sub, redirectUrl, ct);
    }

    /// <inheritdoc />
    public async Task<EarlyEndResult> CancelImmediatelyWithRefundAsync(IBillable<TKey> owner, string name,
        CancellationToken ct = default)
    {
        var sub = await GetActiveSubscriptionOrThrow(owner, name, ct);
        return await _engine.CancelImmediatelyWithRefundAsync(sub, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Payment<TKey>>> GetOutstandingPaymentsAsync(IBillable<TKey> owner, string name,
        CancellationToken ct = default)
    {
        var sub = await GetSubscriptionOrThrow(owner, name, ct);
        return await NativeSubscriptions.OutstandingAsync(_db, sub.Id, ct);
    }

    /// <inheritdoc />
    public async Task<bool> IsSubscribedAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetSubscriptionAsync(owner, name, ct);
        var now = _time.GetUtcNow();
        return sub?.IsActive(now) == true || sub?.OnGracePeriod(now) == true
            || (sub?.OnTrial(now) == true && sub.Status != SubscriptionStatus.Paused);
    }

    /// <inheritdoc />
    public async Task<bool> OnGracePeriodAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetSubscriptionAsync(owner, name, ct);
        return sub?.OnGracePeriod(_time.GetUtcNow()) == true;
    }

    /// <inheritdoc />
    public async Task<bool> OnTrialAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetSubscriptionAsync(owner, name, ct);
        return sub?.OnTrial(_time.GetUtcNow()) == true;
    }

    /// <inheritdoc />
    public async Task<bool> IsCancelledAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
    {
        var sub = await GetSubscriptionAsync(owner, name, ct);
        return sub?.IsCancelled() == true;
    }

    /// <inheritdoc />
    public Task<Subscription<TKey>?> GetSubscriptionAsync(IBillable<TKey> owner, string name, CancellationToken ct = default)
        => _db.Subscriptions.FirstOrDefaultAsync(
            s => s.OwnerId.Equals(owner.Id) && s.Name == name, ct);

    /// <inheritdoc />
    public Task<List<Subscription<TKey>>> GetSubscriptionsAsync(IBillable<TKey> owner, CancellationToken ct = default)
        => _db.Subscriptions.Where(s => s.OwnerId.Equals(owner.Id)).ToListAsync(ct);

    /// <inheritdoc />
    public async Task<string> GetOrCreateMollieCustomerAsync(IBillable<TKey> owner, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(owner.MollieCustomerId))
            return owner.MollieCustomerId;

        var customer = await _mollieClient.CreateCustomerAsync(owner.Name ?? "", owner.Email, ct);
        owner.MollieCustomerId = customer.Id;
        return customer.Id;
    }

    /// <inheritdoc />
    public async Task UpdateMollieCustomerAsync(IBillable<TKey> owner, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(owner.MollieCustomerId);
        await _mollieClient.UpdateCustomerAsync(
            owner.MollieCustomerId, owner.Name, owner.Email, ct);
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> UpdateQuantityAsync(IBillable<TKey> owner, string name,
        int quantity, CancellationToken ct = default)
    {
        var sub = await GetActiveSubscriptionOrThrow(owner, name, ct);
        return await _engine.UpdateQuantityAsync(sub, quantity, ct);
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> IncrementQuantityAsync(IBillable<TKey> owner, string name,
        int count = 1, CancellationToken ct = default)
    {
        var sub = await GetActiveSubscriptionOrThrow(owner, name, ct);
        int current = (int)(sub.Quantity ?? 1);
        return await _engine.UpdateQuantityAsync(sub, current + count, ct);
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> DecrementQuantityAsync(IBillable<TKey> owner, string name,
        int count = 1, CancellationToken ct = default)
    {
        var sub = await GetActiveSubscriptionOrThrow(owner, name, ct);
        int current = (int)(sub.Quantity ?? 1);
        int newQty = Math.Max(1, current - count);
        return await _engine.UpdateQuantityAsync(sub, newQty, ct);
    }

    /// <inheritdoc />
    public IChargeBuilder<TKey> NewCharge(IBillable<TKey> owner, decimal amount, string idempotencyKey)
        => new ChargeBuilder<TKey>(_db, _mollieClient, _eventDispatcher, _options, owner, amount, idempotencyKey, _logger, _time);

    /// <inheritdoc />
    public async Task<PaymentMethodUpdateResult> UpdatePaymentMethodAsync(IBillable<TKey> owner,
        string? redirectUrl = null, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(owner.MollieCustomerId))
            throw new CashierException("Owner has no Mollie customer ID.");

        var payment = await _mollieClient.CreateFirstPaymentAsync(
            owner.MollieCustomerId,
            _options.PaymentMethodUpdateAmount,
            _options.Currency,
            "Update payment method",
            redirectUrl ?? _options.PaymentMethodUpdateRedirectUrl,
            _options.EffectiveWebhookUrl, metadata: null, ct);

        var checkoutUrl = payment.Links?.Checkout?.Href
            ?? throw new CashierException("Mollie did not return a checkout URL for payment method update.");
        return new PaymentMethodUpdateResult(checkoutUrl);
    }

    /// <inheritdoc />
    public async Task<bool> HasValidMandateAsync(IBillable<TKey> owner, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(owner.MollieCustomerId) || string.IsNullOrEmpty(owner.MollieMandateId))
            return false;

        try
        {
            var mandate = await _mollieClient.GetMandateAsync(
                owner.MollieCustomerId, owner.MollieMandateId, ct);
            return mandate.Status == "valid";
        }
        catch (Exception ex) when (!MollieCredentialsRejectedException.IsRejection(ex))
        {
            return false;
        }
    }

    /// <inheritdoc />
    public async Task RevokeMandateAsync(IBillable<TKey> owner, CancellationToken ct = default)
    {
        if (!string.IsNullOrEmpty(owner.MollieCustomerId) && !string.IsNullOrEmpty(owner.MollieMandateId))
        {
            await _mollieClient.RevokeMandateAsync(owner.MollieCustomerId, owner.MollieMandateId, ct);
        }

        var oldMandateId = owner.MollieMandateId;
        owner.MollieMandateId = null;

        await _eventDispatcher.DispatchAsync(
            new Events.MandateCleared<TKey>(oldMandateId ?? "", owner.Id), ct);
    }

    private async Task<Subscription<TKey>> GetSubscriptionOrThrow(IBillable<TKey> owner, string name, CancellationToken ct)
        => await GetSubscriptionAsync(owner, name, ct)
           ?? throw new CashierException($"No active subscription '{name}' found.");

    /// <summary>Active, on its grace period, or past_due and not cancelled yet.</summary>
    private async Task<Subscription<TKey>> GetCancellableSubscriptionOrThrow(IBillable<TKey> owner, string name, CancellationToken ct)
    {
        var sub = await GetSubscriptionOrThrow(owner, name, ct);
        // Pending too: its checkout is still open, and a payment after this cancel is reported.
        if (sub.Status is SubscriptionStatus.PastDue or SubscriptionStatus.Paused or SubscriptionStatus.Pending
            && !sub.EndsAt.HasValue)
            return sub;
        if (!sub.IsActive(_time.GetUtcNow()) && !sub.OnGracePeriod(_time.GetUtcNow()))
            throw new CashierException($"Subscription '{name}' is not active.");
        return sub;
    }

    private async Task<Subscription<TKey>> GetActiveSubscriptionOrThrow(IBillable<TKey> owner, string name, CancellationToken ct)
    {
        var sub = await GetSubscriptionOrThrow(owner, name, ct);
        if (!sub.IsActive(_time.GetUtcNow()) && !sub.OnGracePeriod(_time.GetUtcNow()))
            throw new CashierException($"Subscription '{name}' is not active.");
        return sub;
    }
}
