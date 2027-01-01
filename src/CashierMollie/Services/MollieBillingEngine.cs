using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// The default engine: Mollie owns the recurring cycle. Since 0.6.0 a subscription with a price
/// is registered at Mollie, which charges its gross amount every cycle
/// (<see cref="CashierMollieOptions.Interval"/>, a calendar month by default); before that this engine registered nothing
/// and nothing recurring was ever charged.
/// </summary>
/// <remarks>
/// <para>The price comes from <see cref="IPlanPriceResolver{TKey}"/> when a subscription is
/// created. Without a mandate the first cycle is paid through a Mollie checkout and the webhook
/// registers the subscription once that payment is paid. With a mandate the subscription is
/// active at once, the first cycle is charged from the mandate, and Mollie takes over one cycle
/// later. A trial charges nothing up front; Mollie's first charge falls on the trial's end.</para>
/// <para>Mandate-only subscriptions and subscriptions created before 0.6.0 carry no price and stay
/// purely local, exactly as before.</para>
/// <para>Coupons are still recorded without reducing anything: Mollie charges one constant amount,
/// and a discount on it is not built.</para>
/// </remarks>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public partial class MollieBillingEngine<TKey> : IBillingEngine<TKey> where TKey : IEquatable<TKey>
{
    private readonly CashierDbContext<TKey> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly CashierMollieOptions _options;
    private readonly ICouponService<TKey> _coupons;
    private readonly IPlanPriceResolver<TKey> _prices;
    private readonly IRefundService<TKey> _refunds;
    private readonly ILogger<MollieBillingEngine<TKey>> _logger;
    private readonly TimeProvider _time = TimeProvider.System;

    /// <summary>
    /// Initializes a new instance of <see cref="MollieBillingEngine{TKey}"/>.
    /// </summary>
    /// <param name="db">The CashierMollie database context.</param>
    /// <param name="mollieClient">The Mollie API client facade.</param>
    /// <param name="eventDispatcher">The event dispatcher for lifecycle events.</param>
    /// <param name="options">CashierMollie configuration options.</param>
    /// <param name="coupons">Coupon validation and redemption. Required rather than optional: an
    /// engine that silently cannot apply a coupon is the defect this parameter exists to end.</param>
    /// <param name="prices">Resolves a plan id to the price Mollie charges.</param>
    /// <param name="refunds">Refunds the surplus credit of an upgrade.</param>
    /// <param name="logger">The logger instance.</param>
    public MollieBillingEngine(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ICouponService<TKey> coupons,
        IPlanPriceResolver<TKey> prices,
        IRefundService<TKey> refunds,
        ILogger<MollieBillingEngine<TKey>> logger)
    {
        _db = db;
        _mollieClient = mollieClient;
        _eventDispatcher = eventDispatcher;
        _options = options.Value;
        _coupons = coupons;
        _prices = prices;
        _refunds = refunds;
        _logger = logger;
    }

    /// <summary>
    /// As the constructor without it, with the clock of the subscription lifecycle (billing
    /// cycles, trials, grace periods, cancellations) and of the event outbox.
    /// </summary>
    public MollieBillingEngine(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ICouponService<TKey> coupons,
        IPlanPriceResolver<TKey> prices,
        IRefundService<TKey> refunds,
        ILogger<MollieBillingEngine<TKey>> logger,
        TimeProvider time)
        : this(db, mollieClient, eventDispatcher, options, coupons, prices, refunds, logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public bool RequiresBackgroundProcessing => false;

    // Not a startup banner: it fires on the one call where someone handed this engine a coupon,
    // and it names the code. A startup warning about a feature nobody used would be wallpaper.
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Coupon {Code} was redeemed for subscription {SubscriptionName}, but this engine "
            + "charges Mollie's constant amount, so the redemption cannot reduce anything. "
            + "Use the Managed engine for discounted recurring billing.")]
    private partial void LogCouponRecordedButNoRecurringCharge(string code, string subscriptionName);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Upgrade to subscription {SubscriptionId}: a surplus of {Amount} (net) could not be "
            + "refunded because the payments behind it have no refundable amount left. Refund it manually.")]
    private partial void LogUnrefundedSurplus(long subscriptionId, decimal amount);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Subscription {SubscriptionId} was charged its first cycle but could not be registered "
            + "at Mollie yet; the webhook retries when that payment is reported paid.")]
    private partial void LogRegistrationDeferred(long subscriptionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "Resuming subscription {SubscriptionId} registered {MollieSubscriptionId} at Mollie, the save "
            + "failed, and cancelling it there failed too. Cancel it at Mollie by hand or it charges unseen.")]
    private partial void LogOrphanCancelFailed(long subscriptionId, string mollieSubscriptionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Upgrade to subscription {SubscriptionId}: could not {Step} after the customer was "
            + "charged. The local state is recorded; the step is listed in UpgradeResult.Incomplete.")]
    private partial void LogUpgradeStepFailed(long subscriptionId, string step, Exception exception);

    /// <inheritdoc />
    public async Task<SubscriptionResult<TKey>> CreateSubscriptionAsync(
        IBillable<TKey> owner, string name, string plan,
        SubscriptionOptions options, CancellationToken ct = default)
    {
        ProrationSupport.ThrowIfRequested(options.Prorate);
        MetadataJson.RejectReservedKeys(options.Metadata);

        // Resolved before anything is written, so an unknown plan or a foreign currency leaves
        // no half-created subscription behind. A mandate-only subscription has no price.
        PlanPrice? price = options.MandateOnly
            ? null
            : await NativeSubscriptions.ResolveCheckedAsync(_prices, _options, owner.Id, plan, ct);

        // Ensure Mollie customer exists
        if (string.IsNullOrEmpty(owner.MollieCustomerId))
        {
            var customer = await _mollieClient.CreateCustomerAsync(
                owner.Name ?? "Customer", owner.Email, ct);
            owner.MollieCustomerId = customer.Id;
        }

        var subscription = new Subscription<TKey>
        {
            OwnerId = owner.Id,
            Name = name,
            Plan = plan,
            MollieCustomerId = owner.MollieCustomerId,
            Status = SubscriptionStatus.Pending,
            Quantity = options.Quantity > 1 ? options.Quantity : null,
        };

        if (price != null)
            NativeSubscriptions.ApplyPrice(subscription, price);

        if (options.TrialDays > 0)
            subscription.TrialEndsAt = _time.GetUtcNow().AddDays(options.TrialDays);

        _db.Subscriptions.Add(subscription);
        await _db.SaveChangesAsync(ct);

        // A coupon code is a money instruction. Validate it and record the redemption here, or
        // reject it: until 2026-10-26 this field travelled from the builder into this method and
        // was dropped — full price, no redemption, no event, no error. ValidateAsync throws for an
        // unknown code, which is why an invalid coupon now fails the create instead of being
        // quietly ignored.
        if (!string.IsNullOrWhiteSpace(options.CouponCode))
        {
            await _coupons.RedeemAsync(owner, options.CouponCode, name, ct);

            // Said at the moment it bites, not only in the documentation: Mollie charges one
            // constant amount, so there is nothing for the redemption to reduce.
            LogCouponRecordedButNoRecurringCharge(options.CouponCode, name);
        }

        bool hasMandate = !string.IsNullOrEmpty(owner.MollieMandateId);

        if (price == null)
        {
            // Mandate-only: local and active, nothing registered at Mollie.
            subscription.CycleStartedAt = _time.GetUtcNow();
            await ActivateAsync(subscription, owner.Id, ct);
            return new SubscriptionResult<TKey>(subscription, null, false);
        }

        bool onTrial = subscription.TrialEndsAt.HasValue;

        if (!hasMandate)
        {
            // Checkout. On a trial it only acquires the mandate; otherwise it pays the first
            // cycle. Either way the webhook activates the subscription and registers it at
            // Mollie once this payment is paid.
            decimal amount = onTrial ? _options.PaymentMethodUpdateAmount : price.Gross;
            var molliePayment = await _mollieClient.CreateFirstPaymentAsync(
                owner.MollieCustomerId, amount, _options.Currency,
                onTrial ? $"Payment method for {price.Description}" : price.Description,
                _options.FirstPaymentRedirectUrl,
                _options.EffectiveWebhookUrl, options.Metadata, ct);

            _db.Payments.Add(new Payment<TKey>
            {
                CreatedAt = _time.GetUtcNow(),
                OwnerId = owner.Id,
                SubscriptionId = subscription.Id,
                MolliePaymentId = molliePayment.Id,
                Status = molliePayment.Status ?? "open",
                Amount = amount,
                Currency = _options.Currency,
                AmountNet = onTrial ? null : price.Net,
                TaxRatePercent = onTrial ? null : price.TaxRatePercent,
            });
            await _db.SaveChangesAsync(ct);

            return new SubscriptionResult<TKey>(subscription, molliePayment.Links?.Checkout?.Href, true);
        }

        string mandateId = owner.MollieMandateId!;
        var now = _time.GetUtcNow();

        if (onTrial)
        {
            // Nothing to charge now; Mollie's first charge is the trial's end.
            await NativeSubscriptions.StartAtMollieAsync(_mollieClient, _options, subscription,
                mandateId, subscription.TrialEndsAt!.Value, ct);
        }
        else
        {
            // The first cycle from the mandate, now; Mollie charges from the next cycle on.
            // Active at once rather than when the payment settles: a SEPA debit can take days,
            // and a failure arrives as OrderPaymentFailed through the webhook like any other.
            var molliePayment = await _mollieClient.CreateRecurringPaymentAsync(
                owner.MollieCustomerId, mandateId, price.Gross, _options.Currency,
                price.Description, _options.EffectiveWebhookUrl, options.Metadata, ct);

            var firstCycle = new Payment<TKey>
            {
                CreatedAt = _time.GetUtcNow(),
                OwnerId = owner.Id,
                SubscriptionId = subscription.Id,
                MolliePaymentId = molliePayment.Id,
                Status = molliePayment.Status ?? "pending",
                Amount = price.Gross,
                Currency = _options.Currency,
                AmountNet = price.Net,
                TaxRatePercent = price.TaxRatePercent,
                MollieMandateId = mandateId,
            };
            _db.Payments.Add(firstCycle);

            subscription.CycleStartedAt = now;
            subscription.CycleValueNet = price.Net;
            subscription.Status = SubscriptionStatus.Active;

            // The charge is saved before Mollie is asked to register anything, so a failure there
            // cannot lose it. A failed registration is retried by the webhook once this payment
            // is reported paid.
            await _db.SaveChangesAsync(ct);
            try
            {
                await NativeSubscriptions.StartAtMollieAsync(_mollieClient, _options, subscription,
                    mandateId, BillingCycle.After(now, _options), ct);
                await NativeSubscriptions.SaveRegistrationAsync(_db, _mollieClient, subscription, _logger, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogRegistrationDeferred(subscription.Id, ex);
            }

            // After the registration and through the outbox: the customer is charged, so a throwing
            // handler must neither keep the subscription from being registered at Mollie nor make
            // this call throw (a caller would subscribe and charge again).
            var outbox = Outbox();
            await outbox.RecordAsync(new SubscriptionCreated<TKey>(subscription, owner.Id),
                $"SubscriptionCreated:{subscription.Id}", ct);
            await PaymentEvents.RecordIfFinalAsync(outbox, firstCycle, subscription, ct);
            await PaymentEvents.DispatchAfterChargeAsync(outbox, _logger, firstCycle.MolliePaymentId, ct);
            return new SubscriptionResult<TKey>(subscription, null, false);
        }

        await ActivateAsync(subscription, owner.Id, ct);
        return new SubscriptionResult<TKey>(subscription, null, false);
    }

    private OutboxService<TKey> Outbox() =>
        new(_db, _eventDispatcher, _options.Outbox, _logger, _time);

    /// <summary>
    /// Activates a created subscription and reports it. The event is stored in the same save as the
    /// activation and dispatched through the outbox: a throwing handler is retried later and does
    /// not make the create throw, as a caller would then create the subscription again (on a trial
    /// with a mandate, a second subscription registered at Mollie).
    /// </summary>
    private async Task ActivateAsync(Subscription<TKey> subscription, TKey ownerId, CancellationToken ct)
    {
        var outbox = Outbox();
        subscription.Status = SubscriptionStatus.Active;
        await outbox.RecordAsync(new SubscriptionCreated<TKey>(subscription, ownerId),
            $"SubscriptionCreated:{subscription.Id}", ct, withStateSave: true);
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch
        {
            await outbox.SaveAfterFailureAsync();
            throw;
        }

        try
        {
            await outbox.DispatchRecordedAsync(ct, afterCharge: true);
        }
        // The state is saved: only the caller's own cancellation goes through. A handler's timeout
        // (TaskCanceledException) would otherwise make the create throw and be repeated.
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogCreatedEventFailed(subscription.Id, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Subscription {SubscriptionId} is created, but dispatching SubscriptionCreated failed")]
    private partial void LogCreatedEventFailed(long subscriptionId, Exception ex);

    /// <inheritdoc />
    public Task CancelSubscriptionAsync(Subscription<TKey> subscription, bool immediately,
        CancellationToken ct = default) =>
        CancelAsync(subscription, immediately, refunds: null, ct);

    /// <summary>
    /// Ends a subscription. The refunds it causes are stored in the same save as the end, so a
    /// crash cannot leave the one without the other.
    /// </summary>
    private async Task CancelAsync(Subscription<TKey> subscription, bool immediately, RefundPlan? refunds,
        CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        bool pastDue = subscription.Status == SubscriptionStatus.PastDue;
        if (subscription.Status == SubscriptionStatus.Pending)
        {
            // Never started: no access to run out, not even a trial.
            subscription.EndsAt = now;
            subscription.TrialEndsAt = null;
        }
        else if (immediately || pastDue || subscription.Status == SubscriptionStatus.Paused)
        {
            // past_due: access is already locked and the running cycle is unpaid, so there is no
            // paid time left to run out. It ends now; the debt stays.
            subscription.EndsAt = now;
        }
        else if (NativeSubscriptions.IsPriced(subscription))
        {
            // A priced subscription ends with what was paid for: the running cycle, or the trial.
            subscription.EndsAt = (subscription.CycleStartedAt is { } started
                    ? NativeSubscriptions.CycleEnd(subscription, started, _options)
                    : (DateTimeOffset?)null)
                ?? subscription.TrialEndsAt
                ?? now;
        }
        else
        {
            int graceDays = _options.GracePeriodDays;
            subscription.EndsAt = subscription.CycleStartedAt?.AddDays(graceDays)
                ?? now.AddDays(graceDays);
        }

        // At Mollie first: if that call fails, nothing local claims a cancellation that Mollie
        // would keep charging through.
        await CancelAtMollieAsync(subscription, ct);

        // A past_due subscription stays past_due: the outstanding amount is still owed and payable
        // through PayOutstandingAsync. Once it is paid the subscription becomes cancelled, not
        // active, and nothing registers it at Mollie again (it has an end date).
        bool toldBySync = false;
        if (!pastDue)
            subscription.Status = SubscriptionStatus.Cancelled;
        try
        {
            // Kept across a repeated save: what the sync has told once stays told.
            await SaveWithRefundsAsync(refunds,
                () => SaveCancellationAsync(subscription, () => toldBySync = true, ct), ct);
        }
        catch when (refunds?.Shares.Count > 0)
        {
            // The refunds were not stored, so the end must not be either: a later save on this
            // context would end the subscription without them.
            var entry = _db.Entry(subscription);
            entry.CurrentValues.SetValues(entry.OriginalValues);
            entry.State = EntityState.Unchanged;
            throw;
        }

        if (!toldBySync)
        {
            await _eventDispatcher.DispatchAsync(
                new SubscriptionCancelled<TKey>(subscription, subscription.OwnerId), ct);
        }
    }

    /// <summary>
    /// Saves a cancellation. The subscription sync can record the same stop between our call to
    /// Mollie and this save; our end date then goes on top of it. Any other change throws.
    /// <paramref name="toldBySync"/> is called if the sync's stored event already says what ours
    /// would: the same end date.
    /// </summary>
    private async Task SaveCancellationAsync(Subscription<TKey> subscription, Action toldBySync,
        CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            var entry = _db.Entry(subscription);
            var stored = await entry.GetDatabaseValuesAsync(ct);
            // Only the sync's write is taken over, told apart by the event it stores in the same save.
            // Another writer (an upgrade, a second early end) has settled the unused days itself:
            // overwriting it would refund them twice. Without the outbox the sync cannot be told
            // apart, and the conflict is thrown.
            string syncKey = FormattableString.Invariant(
                $"SubscriptionCancelled:{subscription.Id}:{subscription.MollieSubscriptionId}:");
            if (stored?.GetValue<string>(nameof(Subscription<TKey>.Status)) != SubscriptionStatus.Cancelled
                || stored.GetValue<string?>(nameof(Subscription<TKey>.MollieSubscriptionId))
                    != subscription.MollieSubscriptionId
                || !_options.Outbox.Enabled
                || !await _db.OutboxEvents.AnyAsync(e => e.DedupKey.StartsWith(syncKey), ct))
            {
                throw;
            }

            DateTimeOffset? endsAt = subscription.EndsAt;
            entry.OriginalValues.SetValues(stored);
            entry.CurrentValues.SetValues(stored);
            bool sameEnd = subscription.EndsAt is { } theirs && endsAt is { } ours
                && (theirs - ours).Duration() < TimeSpan.FromSeconds(1);
            subscription.EndsAt = endsAt;
            // Before the save: if it fails and is repeated, the repeat no longer sees the sync.
            if (sameEnd)
                toldBySync();
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task CancelAtMollieAsync(Subscription<TKey> subscription, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(subscription.MollieCustomerId) &&
            NativeSubscriptions.IsRegistered(subscription))
        {
            try
            {
                await _mollieClient.CancelSubscriptionAsync(
                    subscription.MollieCustomerId, subscription.MollieSubscriptionId!, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A run that died after this call left Mollie stopped and us not: that is done.
                if (!await IsCanceledAtMollieAsync(subscription, ct))
                    throw;
            }

            // The id is kept: a payment already under way at Mollie still has to find this
            // subscription. A cancelled Mollie subscription cannot be revived; resuming
            // registers a new one and replaces the id.
        }
    }

    private async Task<bool> IsCanceledAtMollieAsync(Subscription<TKey> subscription, CancellationToken ct)
    {
        try
        {
            var atMollie = await _mollieClient.GetSubscriptionAsync(
                subscription.MollieCustomerId!, subscription.MollieSubscriptionId!, ct);
            return atMollie?.Status == "canceled";
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false; // the refusal to cancel is what the caller hears
        }
    }

    /// <inheritdoc />
    public async Task ResumeSubscriptionAsync(Subscription<TKey> subscription,
        CancellationToken ct = default)
    {
        if (subscription.IsEnded(_time.GetUtcNow()))
            throw new CashierException($"Subscription {subscription.Id} has ended and cannot be resumed.");

        if (NativeSubscriptions.IsPriced(subscription)
            && subscription.Status == SubscriptionStatus.Cancelled
            && subscription.EndsAt > _time.GetUtcNow())
        {
            // Mollie's next charge is the day the cancellation would have taken effect.
            string mandateId = await NativeSubscriptions.LatestMandateAsync(_db, subscription.OwnerId, ct)
                ?? throw new CashierException(
                    "Cannot resume: the owner has no mandate for Mollie to charge the next cycle from.");
            DateTimeOffset endsAt = subscription.EndsAt.Value;
            string? cancelledId = subscription.MollieSubscriptionId;

            // Claim first, as the webhook does. Two resumes at once (or a cancel racing this one)
            // meet on the row's concurrency token here, before Mollie is asked for anything;
            // otherwise both would register a subscription and the one whose id is not stored
            // would charge the customer every cycle with no way to cancel it from here.
            subscription.MollieSubscriptionId = NativeSubscriptions.RegisteringMarker;
            subscription.EndsAt = null;
            subscription.Status = SubscriptionStatus.Active;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                throw new CashierException(
                    $"Subscription {subscription.Id} was changed at the same time (another resume or cancel). "
                    + "Reload it and try again.", ex);
            }

            try
            {
                await NativeSubscriptions.StartAtMollieAsync(_mollieClient, _options, subscription,
                    mandateId, endsAt, ct);
            }
            catch
            {
                // Nothing was registered: back to cancelled, with the old id for payments under way.
                subscription.MollieSubscriptionId = cancelledId;
                subscription.EndsAt = endsAt;
                subscription.Status = SubscriptionStatus.Cancelled;
                await _db.SaveChangesAsync(CancellationToken.None);
                throw;
            }

            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex) when (ex is DbUpdateException or OperationCanceledException)
            {
                // Mollie now has a subscription whose id is not stored. Cancel it, or it charges
                // unseen from the next cycle on. The row keeps its claim; a stale claim is repaired
                // like any other failed registration.
                string orphan = subscription.MollieSubscriptionId!;
                try
                {
                    await _mollieClient.CancelSubscriptionAsync(subscription.MollieCustomerId!, orphan,
                        CancellationToken.None);
                }
                catch (Exception cancelEx)
                {
                    LogOrphanCancelFailed(subscription.Id, orphan, cancelEx);
                }

                throw;
            }
        }
        else
        {
            subscription.EndsAt = null;
            subscription.Status = SubscriptionStatus.Active;
            await _db.SaveChangesAsync(ct);
        }

        await _eventDispatcher.DispatchAsync(
            new SubscriptionResumed<TKey>(subscription, subscription.OwnerId), ct);
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> SwapPlanAsync(Subscription<TKey> subscription,
        string newPlan, SwapOptions? options = null, CancellationToken ct = default)
    {
        ProrationSupport.ThrowIfRequested(options?.Prorate == true);
        if (options?.UnitPrice != null)
            throw new NotSupportedException("MollieNative takes the price from IPlanPriceResolver; leave SwapOptions.UnitPrice unset.");

        string oldPlan = subscription.Plan;

        if (!NativeSubscriptions.IsPriced(subscription))
        {
            // No price, nothing at Mollie: the label is all there is, as before 0.6.0.
            subscription.Plan = newPlan;
        }
        else
        {
            var price = await NativeSubscriptions.ResolveCheckedAsync(
                _prices, _options, subscription.OwnerId, newPlan, ct);

            if (NativeSubscriptions.IsRegistered(subscription))
            {
                // Mollie charges at the start of a cycle, so a new amount sent now is the next
                // charge: the change takes effect at the end of the paid cycle, without a refund.
                // The plan follows when that charge is paid (WebhookService).
                await _mollieClient.UpdateSubscriptionAsync(
                    subscription.MollieCustomerId!, subscription.MollieSubscriptionId!,
                    price.Gross, _options.Currency, price.Description, ct);
                subscription.NextPlan = newPlan == subscription.Plan ? null : newPlan;
            }
            else
            {
                // Not registered at Mollie yet (checkout open): nothing has been charged at the
                // new price's expense, so the plan changes at once.
                subscription.Plan = newPlan;
            }

            NativeSubscriptions.ApplyPrice(subscription, price);
        }

        await _db.SaveChangesAsync(ct);

        await _eventDispatcher.DispatchAsync(
            new SubscriptionPlanSwapped<TKey>(subscription, oldPlan, newPlan, subscription.OwnerId), ct);

        return subscription;
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> UpdateQuantityAsync(Subscription<TKey> subscription,
        int quantity, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        int oldQuantity = (int)(subscription.Quantity ?? 1);
        subscription.Quantity = quantity;
        await _db.SaveChangesAsync(ct);

        await _eventDispatcher.DispatchAsync(
            new SubscriptionQuantityUpdated<TKey>(subscription, oldQuantity, quantity, subscription.OwnerId), ct);

        return subscription;
    }

    /// <inheritdoc />
    public async Task<UpgradeResult<TKey>> UpgradeAsync(IBillable<TKey> owner, string name,
        string newPlan, IReadOnlyCollection<Subscription<TKey>> replaces, UpgradeOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(replaces);
        options ??= new UpgradeOptions();
        var now = _time.GetUtcNow();

        // ── Refuse before anything moves ────────────────────────────────
        if (replaces.Count == 0)
            throw new CashierException("An upgrade replaces at least one subscription.");
        if (replaces.Select(r => r.Id).Distinct().Count() != replaces.Count)
            throw new CashierException("An upgrade lists the same subscription twice.");
        foreach (var r in replaces)
        {
            if (!r.OwnerId.Equals(owner.Id))
                throw new CashierException($"Subscription {r.Id} belongs to another owner.");
            if (r.Status != SubscriptionStatus.Active || r.EndsAt.HasValue)
                throw new CashierException($"Subscription {r.Id} is not active and cannot be replaced.");
            if (!NativeSubscriptions.IsPriced(r))
                throw new CashierException($"Subscription {r.Id} has no price, so its unused value is unknown.");
        }

        // (OwnerId, Name) is unique over every row, ended ones included, so a replaced
        // subscription keeps its name and the new one needs a name never used by this owner.
        // Checked here because the database would refuse it only after the charge.
        bool nameTaken = await _db.Subscriptions.AnyAsync(s => s.OwnerId!.Equals(owner.Id) && s.Name == name, ct);
        if (nameTaken)
            throw new CashierException(
                $"The owner already has a subscription named '{name}' (names are unique per owner, "
                + "ended subscriptions included). Use a new name for the upgraded subscription.");

        string customerId = owner.MollieCustomerId
            ?? throw new CashierException("Owner has no Mollie customer ID.");
        string mandateId = owner.MollieMandateId
            ?? await NativeSubscriptions.LatestMandateAsync(_db, owner.Id, ct)
            ?? throw new CashierException("Owner has no mandate to charge the upgrade from.");

        var price = await NativeSubscriptions.ResolveCheckedAsync(_prices, _options, owner.Id, newPlan, ct);

        // ── The arithmetic, all of it before the first call to Mollie ──
        var values = replaces
            .Select(r =>
            {
                var (days, value) = NativeSubscriptions.UnusedValue(r, _options, now);
                return (Sub: r, Days: days, Value: value);
            })
            .ToList();

        decimal credit = values.Sum(v => v.Value);
        decimal creditApplied = options.OffsetCredit ? Math.Min(credit, price.Net) : 0m;
        decimal chargedNet = price.Net - creditApplied;
        decimal chargedGross = chargedNet > 0m ? Money.Gross(chargedNet, price.TaxRatePercent) : 0m;
        decimal toRefundNet = credit - creditApplied;

        // ── Charge first: if the mandate is refused, nothing else has happened ──
        Mollie.Api.Models.Payment.Response.PaymentResponse? molliePayment = null;
        if (chargedGross > 0m)
        {
            molliePayment = await _mollieClient.CreateRecurringPaymentAsync(
                customerId, mandateId, chargedGross, _options.Currency, price.Description,
                _options.EffectiveWebhookUrl, metadata: null, ct);
        }

        // ── Record everything the charge implies, in one save, before any further call ──
        // From here on a failure must not lose the charge: the payment, the new subscription and
        // the end of the replaced ones are written before Mollie is asked for anything else.
        foreach (var r in replaces)
        {
            r.Status = SubscriptionStatus.Cancelled;
            r.EndsAt = now;
        }

        // ── A surplus to refund is stored with the upgrade and sent afterwards ──
        var refunds = new RefundPlan();
        foreach (var (sub, _, value) in values)
        {
            // Without an offset every value is refunded; with one only what the price did not
            // absorb, taken from the replaced subscriptions in the order given.
            decimal portion = Math.Min(value, toRefundNet);
            if (portion <= 0m)
                continue;
            toRefundNet -= portion;
            refunds.Add(sub, portion);
        }

        var subscription = new Subscription<TKey>
        {
            OwnerId = owner.Id,
            Name = name,
            Plan = newPlan,
            MollieCustomerId = customerId,
            Status = SubscriptionStatus.Active,
            CycleStartedAt = now,
            CycleValueNet = price.Net,
        };
        NativeSubscriptions.ApplyPrice(subscription, price);
        _db.Subscriptions.Add(subscription);

        Payment<TKey>? payment = null;
        if (molliePayment != null)
        {
            payment = new Payment<TKey>
            {
                CreatedAt = _time.GetUtcNow(),
                OwnerId = owner.Id,
                Subscription = subscription,
                MolliePaymentId = molliePayment.Id,
                Status = molliePayment.Status ?? "pending",
                Amount = chargedGross,
                Currency = _options.Currency,
                AmountNet = chargedNet,
                TaxRatePercent = price.TaxRatePercent,
                CreditNet = creditApplied,
                MollieMandateId = mandateId,
            };
            _db.Payments.Add(payment);
        }

        // Unlike an early end, a failed save keeps the requests tracked: the charge is made, so
        // whatever saves the upgrade later must save the refunds it owes with it.
        await SaveWithRefundsAsync(refunds, () => _db.SaveChangesAsync(ct), ct, keepOnFailure: true);

        foreach (var r in replaces)
            r.ReplacedBySubscriptionId = subscription.Id;
        await _db.SaveChangesAsync(ct);

        // ── The Mollie side. Each step is attempted, and a failure is reported, not thrown ──
        // Throwing now would tell the caller the upgrade failed although the customer was charged.
        var incomplete = new List<string>();

        foreach (var r in replaces)
        {
            try
            {
                await CancelAtMollieAsync(r, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Mollie may charge it once more; the webhook cancels it again when that payment
                // arrives after the end date.
                LogUpgradeStepFailed(subscription.Id, "cancel replaced subscription at Mollie", ex);
                incomplete.Add($"Cancel subscription {r.Id} at Mollie");
            }
        }

        try
        {
            await NativeSubscriptions.StartAtMollieAsync(_mollieClient, _options, subscription, mandateId,
                BillingCycle.After(now, _options), ct);
            await NativeSubscriptions.SaveRegistrationAsync(_db, _mollieClient, subscription, _logger, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Retried by the webhook when the upgrade payment is reported paid.
            LogUpgradeStepFailed(subscription.Id, "register the new subscription at Mollie", ex);
            incomplete.Add($"Register subscription {subscription.Id} at Mollie");
        }

        // ── Refund a surplus last: a refund that fails leaves money owed, not service missing ──
        var refunded = new Dictionary<long, decimal>();
        decimal unrefunded = 0m;
        decimal pending = 0m;
        foreach (var share in refunds.Shares)
        {
            var outcome = await SendRefundsAsync(share, ct);
            refunded[share.Replaced.Id] = outcome.Gross;
            unrefunded += outcome.LeftNet;
            pending += outcome.PendingGross;
            if (outcome.Failed)
                incomplete.Add($"Refund for subscription {share.Replaced.Id}");
            else if (outcome.PendingGross > 0m)
                incomplete.Add($"Refund for subscription {share.Replaced.Id} is still pending");
        }

        if (unrefunded > 0m)
            LogUnrefundedSurplus(subscription.Id, unrefunded);

        var result = new UpgradeResult<TKey>(
            subscription,
            price,
            values.Select(v => new ReplacedSubscriptionCredit(
                v.Sub.Id, v.Sub.Plan, v.Days, v.Value, refunded.GetValueOrDefault(v.Sub.Id))).ToList(),
            creditApplied,
            chargedNet,
            chargedGross,
            payment,
            unrefunded,
            incomplete)
        {
            PendingGross = pending,
        };

        // Through the outbox: the customer is charged (or credited), so a throwing handler must
        // not make this call throw and invite a second upgrade.
        var outbox = Outbox();
        foreach (var r in replaces)
            await outbox.RecordAsync(new SubscriptionCancelled<TKey>(r, owner.Id), $"SubscriptionCancelled:{r.Id}", ct);
        await outbox.RecordAsync(new SubscriptionCreated<TKey>(subscription, owner.Id),
            $"SubscriptionCreated:{subscription.Id}", ct);
        await outbox.RecordAsync(new SubscriptionUpgraded<TKey>(result, owner.Id),
            $"SubscriptionUpgraded:{subscription.Id}", ct);
        if (payment != null)
            await PaymentEvents.RecordIfFinalAsync(outbox, payment, subscription, ct);
        await PaymentEvents.DispatchAfterChargeAsync(outbox, _logger,
            payment?.MolliePaymentId ?? $"upgrade to subscription {subscription.Id}", ct);

        return result;
    }

    /// <summary>One refund of a plan: a part of a payment, stored under a key of the library's own.</summary>
    private sealed record PlannedRefund(Payment<TKey> Payment, RefundRequest<TKey> Request, decimal CoveredNet);

    /// <summary>What one replaced or ended subscription gets back.</summary>
    private sealed class RefundShare(Subscription<TKey> replaced, decimal net)
    {
        public Subscription<TKey> Replaced { get; } = replaced;

        public decimal Net { get; } = net;

        public List<PlannedRefund> Parts { get; } = [];

        /// <summary>Net value no refundable payment covers.</summary>
        public decimal LeftNet { get; set; } = net;
    }

    private sealed class RefundPlan
    {
        public List<RefundShare> Shares { get; } = [];

        public void Add(Subscription<TKey> replaced, decimal net) => Shares.Add(new RefundShare(replaced, net));
    }

    /// <summary>
    /// Adds the plan's refund requests to the context and saves them together with what
    /// <paramref name="save"/> writes. A payment another refund moved meanwhile is read and
    /// planned again; on any other failure the requests are dropped, so no later save writes them.
    /// </summary>
    private async Task SaveWithRefundsAsync(RefundPlan? plan, Func<Task> save, CancellationToken ct,
        bool keepOnFailure = false)
    {
        if (plan is null || plan.Shares.Count == 0)
        {
            await save();
            return;
        }

        for (int attempt = 1; ; attempt++)
        {
            try
            {
                foreach (var share in plan.Shares)
                    await PlanRefundsAsync(share, ct);
                await save();
                return;
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < 3 && ex.Entries.All(e => e.Entity is Payment<TKey>))
            {
                Discard(plan);
            }
            catch when (!keepOnFailure)
            {
                Discard(plan);
                throw;
            }
        }
    }

    private void Discard(RefundPlan plan)
    {
        foreach (var share in plan.Shares)
        {
            foreach (var part in share.Parts)
            {
                _db.Entry(part.Request).State = EntityState.Detached;
                RefundRequests.Unbook(_db, part.Payment);
            }

            share.Parts.Clear();
            share.LeftNet = share.Net;
        }
    }

    /// <summary>
    /// Splits a net amount of a replaced subscription's value onto the payments that paid for it:
    /// its own, then those of the subscriptions it replaced in turn, most recent first. Each part
    /// is refunded at the tax rate that payment was charged at.
    /// </summary>
    private async Task PlanRefundsAsync(RefundShare share, CancellationToken ct)
    {
        var replaced = share.Replaced;
        var ownerSubs = await _db.Subscriptions
            .Where(s => s.OwnerId!.Equals(replaced.OwnerId))
            .Select(s => new { s.Id, s.ReplacedBySubscriptionId })
            .ToListAsync(ct);

        // The replaced subscription plus every one that was replaced into it, transitively. A
        // credit-only cycle has no payment of its own; its value is still sitting in these.
        var lineage = new HashSet<long> { replaced.Id };
        bool grew = true;
        while (grew)
        {
            grew = false;
            foreach (var s in ownerSubs)
            {
                if (s.ReplacedBySubscriptionId is long into && lineage.Contains(into) && lineage.Add(s.Id))
                    grew = true;
            }
        }

        var lineageIds = lineage.ToList();
        var payments = await _db.Payments
            .Where(p => p.SubscriptionId != null && lineageIds.Contains(p.SubscriptionId.Value)
                && p.Status == "paid" && p.AmountNet != null)
            .ToListAsync(ct);

        long cycle = replaced.CycleStartedAt?.UtcTicks ?? 0;
        foreach (var p in payments.OrderByDescending(p => p.PaidAt))
        {
            if (share.LeftNet <= 0m)
                break;
            // What another context refunded since this one read the row must be seen.
            var entry = _db.Entry(p);
            if (entry.State == EntityState.Unchanged)
                await entry.ReloadAsync(ct);
            decimal refundable = p.Amount - p.AmountRefunded - p.AmountChargedBack;
            if (refundable <= 0m)
                continue;

            decimal rate = p.TaxRatePercent ?? 0m;
            decimal gross = Money.Gross(share.LeftNet, rate);
            decimal coveredNet = share.LeftNet;
            if (gross > refundable)
            {
                gross = refundable;
                coveredNet = Money.RoundCents(refundable / (1m + (rate / 100m)));
            }

            var request = RefundRequests.Add(_db, p,
                FormattableString.Invariant($"{RefundRequests.ReservedPrefix}unused:{replaced.Id}:{cycle}:{p.Id}"),
                gross, $"Unused days of {replaced.Plan}", _time.GetUtcNow());
            share.Parts.Add(new PlannedRefund(p, request, coveredNet));
            share.LeftNet = Math.Max(0m, share.LeftNet - coveredNet);
        }
    }

    /// <summary>
    /// Sends the stored refunds of a share. Each one is tried: an unsent one stays booked and the
    /// recovery job sends it, so it must not be reported as owed.
    /// </summary>
    /// <returns>The gross amount Mollie confirmed, the net amount still owed, the gross amount
    /// that is stored but not confirmed, and whether a refund failed.</returns>
    private async Task<(decimal Gross, decimal LeftNet, decimal PendingGross, bool Failed)> SendRefundsAsync(
        RefundShare share, CancellationToken ct)
    {
        decimal refunded = 0m;
        decimal pending = 0m;
        decimal left = share.LeftNet;
        bool failed = false;
        foreach (var (payment, request, coveredNet) in share.Parts)
        {
            try
            {
                var refund = await _refunds.RefundAsync(payment, request.IdempotencyKey, request.Amount,
                    request.Description, ct);
                if (refund.Status is "failed" or "canceled")
                {
                    left += coveredNet;
                    failed = true;
                }
                else
                {
                    refunded += request.Amount;
                }
            }
            catch (Exception ex) when (ManagedBillingEngine<TKey>.IsRefusal(ex) && !ct.IsCancellationRequested)
            {
                LogUpgradeStepFailed(share.Replaced.Id, "refund part of the unused days", ex);
                left += coveredNet;
                failed = true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogUpgradeStepFailed(share.Replaced.Id, "confirm a refund of the unused days", ex);
                pending += request.Amount;
            }
        }

        return (refunded, left, pending, failed);
    }

    /// <inheritdoc />
    public async Task<int> RepriceAsync(TKey ownerId, CancellationToken ct = default)
    {
        var subscriptions = await _db.Subscriptions
            .Where(s => s.OwnerId!.Equals(ownerId) && s.Status == SubscriptionStatus.Active
                && s.EndsAt == null && s.PriceNet != null)
            .ToListAsync(ct);

        int changed = 0;
        foreach (var subscription in subscriptions)
        {
            // A pending downgrade is what Mollie charges next, so that is what gets repriced.
            var price = await NativeSubscriptions.ResolveCheckedAsync(
                _prices, _options, ownerId, subscription.NextPlan ?? subscription.Plan, ct);

            if (!NativeSubscriptions.IsRegistered(subscription))
            {
                // Active and priced but not at Mollie: a registration that failed after the
                // customer paid (or a claim left by a process that died). Repaired here at the new
                // price, from the end of what was paid for. A claim younger than StaleClaim is a
                // webhook still at work and is left alone.
                bool claimFresh = subscription.MollieSubscriptionId == NativeSubscriptions.RegisteringMarker
                    && subscription.UpdatedAt > DateTimeOffset.UtcNow - NativeSubscriptions.StaleClaim;
                string? mandateId = await NativeSubscriptions.LatestMandateAsync(_db, ownerId, ct);
                if (claimFresh || mandateId == null || (subscription.CycleStartedAt == null && subscription.TrialEndsAt == null))
                    continue;

                NativeSubscriptions.ApplyPrice(subscription, price);
                var now = _time.GetUtcNow();
                DateTimeOffset start = subscription.TrialEndsAt > now
                    ? subscription.TrialEndsAt.Value
                    : subscription.CycleStartedAt is { } started
                        ? NativeSubscriptions.CycleEnd(subscription, started, _options)
                        : now;
                await NativeSubscriptions.StartAtMollieAsync(_mollieClient, _options, subscription,
                    mandateId, start < now ? now : start, ct);
                await NativeSubscriptions.SaveRegistrationAsync(_db, _mollieClient, subscription, _logger, ct);
                changed++;
                continue;
            }

            bool amountChanged = price.Gross != NativeSubscriptions.GrossPerCycle(subscription);
            bool textChanged = !string.Equals(price.Description, subscription.Description, StringComparison.Ordinal);
            if (amountChanged || textChanged)
            {
                await _mollieClient.UpdateSubscriptionAsync(
                    subscription.MollieCustomerId!, subscription.MollieSubscriptionId!,
                    price.Gross, _options.Currency, price.Description, ct);
                changed++;
            }

            NativeSubscriptions.ApplyPrice(subscription, price);
        }

        await _db.SaveChangesAsync(ct);
        return changed;
    }

    /// <inheritdoc />
    public Task<OutstandingPaymentResult> PayOutstandingAsync(IBillable<TKey> owner,
        Subscription<TKey> subscription, string? redirectUrl = null, CancellationToken ct = default) =>
        NativeSubscriptions.PayOutstandingAsync(_db, _mollieClient, _options, owner, subscription, redirectUrl,
            _time.GetUtcNow(), ct);

    /// <inheritdoc />
    public async Task<EarlyEndResult> CancelImmediatelyWithRefundAsync(Subscription<TKey> subscription,
        CancellationToken ct = default)
    {
        if (!NativeSubscriptions.IsPriced(subscription))
            throw new CashierException($"Subscription {subscription.Id} has no price, so its unused value is unknown.");
        if (subscription.Status != SubscriptionStatus.Active || subscription.EndsAt.HasValue)
            throw new CashierException($"Subscription {subscription.Id} is not active; nothing is left to end or refund.");

        var now = _time.GetUtcNow();
        var (days, value) = NativeSubscriptions.UnusedValue(subscription, _options, now);

        // Stop the charging first: a refund that fails afterwards leaves money owed, while the
        // opposite order could refund a cycle and then charge the next one.
        var refunds = new RefundPlan();
        if (value > 0m)
            refunds.Add(subscription, value);
        await CancelAsync(subscription, immediately: true, refunds, ct);

        if (value <= 0m)
            return new EarlyEndResult(days, 0m, 0m, 0m);

        // The subscription is ended either way; what could not be refunded is reported, not
        // thrown, so the caller knows exactly what is still owed.
        var (gross, left, pending, _) = await SendRefundsAsync(refunds.Shares[0], ct);
        if (left > 0m)
            LogUnrefundedSurplus(subscription.Id, left);
        return new EarlyEndResult(days, value, gross, left) { PendingGross = pending };
    }

    /// <inheritdoc />
    public Task ProcessDueItemsAsync(CancellationToken ct = default)
        => Task.CompletedTask; // No-op for Mollie native engine
}
