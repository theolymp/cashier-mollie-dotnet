using CashierMollie.Exceptions;
using System.Diagnostics.Metrics;
using System.Globalization;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Mollie.Api.Models.Payment.Response;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Billing engine that manages its own billing cycle using mandate payments.
/// Unlike <see cref="MollieBillingEngine{TKey}"/>, this engine does NOT create
/// Mollie subscriptions. Instead, it schedules <see cref="OrderItem{TKey}"/> records
/// with a <see cref="OrderItem{TKey}.ProcessAt"/> date and processes them via
/// <see cref="ProcessDueItemsAsync"/>, creating on-demand recurring payments.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public partial class ManagedBillingEngine<TKey> : IBillingEngine<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>Default billing interval in days for monthly subscriptions.</summary>
    private const int DefaultBillingIntervalDays = 30;

    private readonly CashierDbContext<TKey> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly CashierMollieOptions _options;
    private readonly ILogger<ManagedBillingEngine<TKey>> _logger;
    private readonly ICouponService<TKey> _coupons;
    private readonly TimeProvider _time = TimeProvider.System;

    /// <summary>
    /// Initializes a new instance of <see cref="ManagedBillingEngine{TKey}"/>.
    /// </summary>
    /// <param name="db">The CashierMollie database context.</param>
    /// <param name="mollieClient">The Mollie API client facade.</param>
    /// <param name="eventDispatcher">The event dispatcher for lifecycle events.</param>
    /// <param name="options">CashierMollie configuration options.</param>
    /// <param name="logger">The logger instance.</param>
    /// <param name="coupons">Coupon validation, redemption and discount calculation. Required
    /// rather than optional: an engine that silently cannot apply a coupon is the defect this
    /// parameter exists to end.</param>
    public ManagedBillingEngine(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ILogger<ManagedBillingEngine<TKey>> logger,
        ICouponService<TKey> coupons)
    {
        _db = db;
        _mollieClient = mollieClient;
        _eventDispatcher = eventDispatcher;
        _options = options.Value;
        _logger = logger;
        _coupons = coupons;
    }

    /// <summary>
    /// As the constructor without it, with the clock of the subscription lifecycle and the
    /// dunning schedule: billing cycles, trials, grace periods, cancellations and <c>HasAccess</c>.
    /// </summary>
    public ManagedBillingEngine(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ILogger<ManagedBillingEngine<TKey>> logger,
        ICouponService<TKey> coupons,
        TimeProvider time)
        : this(db, mollieClient, eventDispatcher, options, logger, coupons)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    /// <inheritdoc />
    public bool RequiresBackgroundProcessing => true;

    /// <inheritdoc />
    public async Task<SubscriptionResult<TKey>> CreateSubscriptionAsync(
        IBillable<TKey> owner, string name, string plan,
        SubscriptionOptions options, CancellationToken ct = default)
    {
        ProrationSupport.ThrowIfRequested(options.Prorate);
        MetadataJson.RejectReservedKeys(options.Metadata);

        // Ensure Mollie customer exists
        if (string.IsNullOrEmpty(owner.MollieCustomerId))
        {
            var customer = await _mollieClient.CreateCustomerAsync(
                owner.Name ?? "Customer", owner.Email, ct);
            owner.MollieCustomerId = customer.Id;
        }

        var subscription = new Subscription<TKey>
        {
            Metadata = MetadataJson.Serialise(options.Metadata),
            OwnerId = owner.Id,
            Name = name,
            Plan = plan,
            MollieCustomerId = owner.MollieCustomerId,
            Status = SubscriptionStatus.Pending,
            Quantity = options.Quantity > 1 ? options.Quantity : null,
        };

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
        }

        string? checkoutUrl = null;
        bool requiresAction = false;

        if (string.IsNullOrEmpty(owner.MollieMandateId) && !options.MandateOnly)
        {
            // First payment flow — redirect to Mollie checkout to acquire a mandate
            var molliePayment = await _mollieClient.CreateFirstPaymentAsync(
                owner.MollieCustomerId, _options.PaymentMethodUpdateAmount, _options.Currency,
                $"First payment for {plan}",
                _options.FirstPaymentRedirectUrl,
                _options.EffectiveWebhookUrl, options.Metadata, ct);

            var localPayment = new Payment<TKey>
            {
                CreatedAt = _time.GetUtcNow(),
                OwnerId = owner.Id,
                SubscriptionId = subscription.Id,
                MolliePaymentId = molliePayment.Id,
                Status = molliePayment.Status ?? "open",
                Amount = _options.PaymentMethodUpdateAmount,
                Currency = _options.Currency,
            };
            _db.Payments.Add(localPayment);
            await _db.SaveChangesAsync(ct);

            checkoutUrl = molliePayment.Links?.Checkout?.Href;
            requiresAction = true;
        }
        else
        {
            // Direct activation — mandate exists or mandate-only mode
            var now = _time.GetUtcNow();
            subscription.Status = SubscriptionStatus.Active;
            subscription.CycleStartedAt = now;

            // Schedule the first billing OrderItem.
            // UnitPrice starts at 0 — consumers should set pricing via the OrderItem
            // before the item is processed, or use a pricing hook/event.
            var firstItem = new OrderItem<TKey>
            {
                SubscriptionId = subscription.Id,
                OwnerId = owner.Id,
                Description = $"{plan} subscription",
                Currency = _options.Currency,
                UnitPrice = 0m,
                Quantity = options.Quantity > 0 ? options.Quantity : 1,
                ProcessAt = now.AddDays(DefaultBillingIntervalDays),
                // Stored here because recurring charges are created from order items: this is the
                // only thing that carries the dictionary past the first payment. Note the branch
                // -- an item is scheduled on direct activation, so a subscription that goes
                // through the checkout flow has none yet and nothing to hang metadata on.
                Metadata = MetadataJson.Serialise(options.Metadata),
            };
            _db.OrderItems.Add(firstItem);

            // Stored in the same save and dispatched through the outbox: a throwing handler must not
            // make this call throw, as a caller would then create (and later charge) a second one.
            var outbox = new OutboxService<TKey>(_db, _eventDispatcher, _options.Outbox, _logger, _time);
            await outbox.RecordAsync(new SubscriptionCreated<TKey>(subscription, owner.Id),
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
            // The state is saved: only the caller's own cancellation goes through. A handler's
            // timeout (TaskCanceledException) would otherwise make the create throw and be repeated.
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogCreatedEventFailed(subscription.Id, ex);
            }
        }

        return new SubscriptionResult<TKey>(subscription, checkoutUrl, requiresAction);
    }

    /// <inheritdoc />
    public async Task CancelSubscriptionAsync(Subscription<TKey> subscription, bool immediately,
        CancellationToken ct = default)
    {
        if (subscription.Status == SubscriptionStatus.Pending)
        {
            // Never started: no access to run out, not even a trial.
            subscription.EndsAt = _time.GetUtcNow();
            subscription.TrialEndsAt = null;
        }
        else if (immediately)
        {
            subscription.EndsAt = _time.GetUtcNow();
        }
        else
        {
            int graceDays = _options.GracePeriodDays;
            subscription.EndsAt = subscription.CycleStartedAt?.AddDays(graceDays)
                ?? _time.GetUtcNow().AddDays(graceDays);
        }

        subscription.Status = SubscriptionStatus.Cancelled;
        await _db.SaveChangesAsync(ct);

        // ManagedEngine does NOT cancel on Mollie — no Mollie subscription exists.

        await _eventDispatcher.DispatchAsync(
            new SubscriptionCancelled<TKey>(subscription, subscription.OwnerId), ct);
    }

    /// <inheritdoc />
    public async Task ResumeSubscriptionAsync(Subscription<TKey> subscription,
        CancellationToken ct = default)
    {
        if (subscription.IsEnded(_time.GetUtcNow()))
            throw new CashierException($"Subscription {subscription.Id} has ended and cannot be resumed.");

        subscription.EndsAt = null;
        subscription.Status = SubscriptionStatus.Active;
        await _db.SaveChangesAsync(ct);

        await _eventDispatcher.DispatchAsync(
            new SubscriptionResumed<TKey>(subscription, subscription.OwnerId), ct);
    }

    /// <inheritdoc />
    public async Task<Subscription<TKey>> SwapPlanAsync(Subscription<TKey> subscription,
        string newPlan, SwapOptions? options = null, CancellationToken ct = default)
    {
        ProrationSupport.ThrowIfRequested(options?.Prorate == true);

        string oldPlan = subscription.Plan;

        // ManagedEngine: set NextPlan for next-cycle swap by default.
        // The plan swap takes effect when the next OrderItem is processed.
        var pending = await _db.OrderItems
            .Where(i => i.SubscriptionId == subscription.Id && i.ProcessedAt == null)
            .ToListAsync(ct);

        if (options?.UnitPrice is { } unitPrice)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(unitPrice, nameof(options));
            if (pending.Count == 0)
                throw new CashierException($"Subscription {subscription.Id} has no pending order item to price.");
            if (pending.Exists(i => IsChargingMark(i.MolliePaymentStatus)))
                throw new CashierException($"Subscription {subscription.Id} is being charged; swap again later.");
            foreach (var item in pending)
                item.UnitPrice = unitPrice;
        }
        else if (pending.Count > 0 && newPlan != (subscription.NextPlan ?? oldPlan))
        {
            // The price lives on the order item; without a new one the old amount would be charged.
            throw new CashierException(
                $"Swapping subscription {subscription.Id} to another plan needs SwapOptions.UnitPrice.");
        }

        subscription.NextPlan = newPlan;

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

    /// <summary>Not supported: upgrades with credit are built for the MollieNative engine.</summary>
    public Task<UpgradeResult<TKey>> UpgradeAsync(IBillable<TKey> owner, string name, string newPlan,
        IReadOnlyCollection<Subscription<TKey>> replaces, UpgradeOptions? options = null,
        CancellationToken ct = default) =>
        throw new NotSupportedException(
            "UpgradeAsync is implemented for the MollieNative engine only. On the Managed engine the "
            + "consumer prices each order item and can credit the remainder there.");

    /// <inheritdoc />
    public Task<OutstandingPaymentResult> PayOutstandingAsync(IBillable<TKey> owner, Subscription<TKey> subscription,
        string? redirectUrl = null, CancellationToken ct = default) =>
        NativeSubscriptions.PayOutstandingAsync(_db, _mollieClient, _options, owner, subscription, redirectUrl,
            _time.GetUtcNow(), ct);

    /// <summary>Not supported on the Managed engine.</summary>
    public Task<EarlyEndResult> CancelImmediatelyWithRefundAsync(Subscription<TKey> subscription,
        CancellationToken ct = default) =>
        throw new NotSupportedException("CancelImmediatelyWithRefundAsync is implemented for the MollieNative engine only.");

    /// <summary>Not supported: the Managed engine charges what the consumer prices per order item.</summary>
    public Task<int> RepriceAsync(TKey ownerId, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "RepriceAsync is implemented for the MollieNative engine only. On the Managed engine "
            + "set the price on the pending order item.");

    /// <inheritdoc />
    /// <summary>
    /// Fills in <see cref="Order{TKey}.Number"/> from the configured format, or leaves it null.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>OrderNumberFormat</c> was one of the options documented as read by nothing. Wiring it is
    /// additive: <c>Number</c> was previously **always** null, so no consumer can be relying on a
    /// value, and the default format was already documented as its intended meaning.
    /// </para>
    /// <para>
    /// <b>A bad format must not stop a billing run.</b> The value is consumer configuration, so it
    /// can be malformed (<c>{1}</c>, an unbalanced brace) or longer than the column's 50
    /// characters. Either would otherwise throw inside the charge loop -- after the money was
    /// taken -- and the catch would report a failed payment for a successful charge. Both cases
    /// log and leave the number null instead: an order without a number is a cosmetic gap, an
    /// order rolled back after a charge is not.
    /// </para>
    /// </remarks>
    private void AssignOrderNumber(Order<TKey> order)
    {
        const int numberColumnLength = 50;
        if (string.IsNullOrWhiteSpace(_options.OrderNumberFormat))
        {
            return;
        }

        string formatted;
        try
        {
            formatted = string.Format(
                CultureInfo.InvariantCulture, _options.OrderNumberFormat, order.Id);
        }
        catch (FormatException)
        {
            LogOrderNumberFormatInvalid(order.Id);
            return;
        }

        if (formatted.Length > numberColumnLength)
        {
            LogOrderNumberTooLong(order.Id, formatted.Length);
            return;
        }

        order.Number = formatted;
    }

    /// <summary>
    /// Schedules a first order item for active subscriptions that have none.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The gap this closes.</b> An order item was created in exactly one place:
    /// <c>CreateSubscriptionAsync</c>, and only on its direct-activation branch. A subscription
    /// that went through the first-payment checkout flow is activated by the webhook instead --
    /// which sets <c>Active</c> and <c>CycleStartedAt</c> and dispatches <c>SubscriptionCreated</c>
    /// -- and nothing ever scheduled anything for it. On this engine that means an active
    /// subscription that **never bills**, silently, for as long as it exists.
    /// </para>
    /// <para>
    /// <b>Why here and not in the webhook.</b> The webhook service is engine-agnostic and holds
    /// neither the options nor a logger, so teaching it to schedule would mean changing a public
    /// constructor -- and it would still only help subscriptions activated after the change. A
    /// pass on the timer that already runs costs no new dependency, no public surface, and heals
    /// rows that are already stuck. It is also idempotent by construction: it acts only where the
    /// count of order items is zero.
    /// </para>
    /// <para>
    /// <b>Zero items is the discriminator, not zero unprocessed items.</b> A subscription billing
    /// normally always has at least the processed item and its successor, so it never matches. A
    /// subscription with no item at all can only have come from the path above.
    /// </para>
    /// <para>
    /// <c>ProcessAt</c> is derived from <c>CycleStartedAt</c> rather than from now, so the first
    /// cycle is measured from the payment that started it and not from whenever the timer happened
    /// to notice. <c>UnitPrice</c> starts at 0, exactly as on the direct path -- pricing is the
    /// consumer's, and an unpriced item is skipped rather than charged.
    /// </para>
    /// </remarks>
    private async Task ScheduleMissingFirstItemsAsync(DateTimeOffset now, CancellationToken ct)
    {
        // EndsAt set means cancelled or in a grace period: no new cycle should be scheduled for it.
        var stranded = await _db.Subscriptions
            .Where(s => s.Status == SubscriptionStatus.Active
                     && s.EndsAt == null
                     && !_db.OrderItems.Any(i => i.SubscriptionId == s.Id))
            .ToListAsync(ct);

        if (stranded.Count == 0)
        {
            return;
        }

        foreach (var subscription in stranded)
        {
            var start = subscription.CycleStartedAt ?? now;
            _db.OrderItems.Add(new OrderItem<TKey>
            {
                SubscriptionId = subscription.Id,
                OwnerId = subscription.OwnerId,
                Description = $"{subscription.Plan} subscription",
                Currency = _options.Currency,
                UnitPrice = 0m,
                Metadata = subscription.Metadata,
                // One, never Subscription.Quantity -- and that is the fix, not a shortcut.
                //
                // Until 0.5.0 this line read the seat count off the subscription, which made this
                // the ONE path where that field reached a charge: the ordinary cycle copies the
                // PREVIOUS item's quantity, and three XML summaries said nothing read the field
                // for billing. The item is created unpriced, so it looked inert, and it was not --
                // pricing it, which is the step those same summaries prescribe for seats, billed
                // UnitPrice * seat count.
                //
                // Resolved by making the claim true rather than by making seats real: seat-based
                // billing is a feature this library does not have and MollieNative cannot have,
                // so one silent path into it was an inconsistency, not a head start. A consumer
                // who wants a quantity sets it on the item together with the price, exactly as on
                // every other path. Breaking, with the maintainer's decision on 2026-11-09 and
                // the measurement that no consumer reads this path today.
                Quantity = 1,
                ProcessAt = start.AddDays(DefaultBillingIntervalDays),
            });
            LogScheduledMissingFirstItem(subscription.Id);
        }

        await _db.SaveChangesAsync(ct);
    }

    /// <summary>The customer's newest valid mandate, or <c>null</c>; a failed lookup skips the item.</summary>
    private async Task<string?> FindMandateAtMollieAsync(string customerId, long itemId, CancellationToken ct)
    {
        try
        {
            var list = await _mollieClient.GetMandateListAsync(customerId, ct);
            return list?.Items?.Where(m => m.Status == "valid").MaxBy(m => m.CreatedAt)?.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !MollieCredentialsRejectedException.IsRejection(ex))
        {
            LogMandateLookupFailed(ex, itemId);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not look up the mandate at Mollie for order item {OrderItemId}")]
    private partial void LogMandateLookupFailed(Exception ex, long orderItemId);

    public async Task ProcessDueItemsAsync(CancellationToken ct = default)
    {
        var now = _time.GetUtcNow();

        await ScheduleMissingFirstItemsAsync(now, ct);

        // Find all unprocessed OrderItems that are due
        // EF Core's SQLite provider cannot compare a DateTimeOffset, so there the due check runs here.
        bool sqlite = _db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
        var pending = _db.OrderItems
            .Include(i => i.Subscription)
            .Where(i => i.ProcessAt != null && i.ProcessedAt == null);
        if (!sqlite)
            pending = pending.Where(i => i.ProcessAt <= now);
        var dueItems = await pending.ToListAsync(ct);
        if (sqlite)
            dueItems.RemoveAll(i => i.ProcessAt > now);

        await CountActiveWithoutPendingItemAsync(ct);

        foreach (var item in dueItems)
        {
            // One item never stops the others: an event handler that throws would otherwise
            // leave every later due subscription unbilled, on every run.
            try
            {
                await ProcessItemAsync(item, now, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && MollieCredentialsRejectedException.IsRejection(ex))
            {
                // Every other item would fail the same way: stop the run, loudly.
                LogCredentialsRejected(item.Id, ex);
                CountSkip("credentials_rejected");
                await DiscardPendingAsync(ct);
                throw new MollieCredentialsRejectedException(ex);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !MollieCredentialsRejectedException.IsRejection(ex))
            {
                LogOrderItemProcessingFailed(item.Id, ex);
                CountSkip("failed");
                await DiscardPendingAsync(ct);
            }
        }
    }

    /// <summary>An active subscription that nothing will ever charge again: reported, not repaired.</summary>
    private async Task CountActiveWithoutPendingItemAsync(CancellationToken ct)
    {
        var forgotten = await _db.Subscriptions
            .Where(s => s.Status == SubscriptionStatus.Active
                     && s.EndsAt == null
                     && !_db.OrderItems.Any(i => i.SubscriptionId == s.Id && i.ProcessedAt == null && i.ProcessAt != null))
            .Select(s => s.Id)
            .ToListAsync(ct);
        foreach (var id in forgotten)
        {
            LogNoPendingItem(id);
            CountSkip("no_pending_item");
        }
    }

    private async Task ProcessItemAsync(OrderItem<TKey> item, DateTimeOffset now, CancellationToken ct)
    {
            var subscription = item.Subscription;
            if (subscription == null || subscription.Status != SubscriptionStatus.Active)
            {
                LogSkippedInactiveSubscription(item.Id);
                CountSkip(subscription?.Status ?? "no_subscription");
                return;
            }

            var customerId = subscription.MollieCustomerId;
            if (string.IsNullOrEmpty(customerId))
            {
                LogSkippedNoCustomer(item.Id);
                CountSkip("no_customer");
                return;
            }

            // Look up the mandate from the most recent successful payment for this owner
            // Newest first, decided here: SQLite cannot order by a DateTimeOffset.
            var mandates = await _db.Payments
                .Where(p => p.OwnerId!.Equals(item.OwnerId) && p.MollieMandateId != null)
                .Select(p => new { p.CreatedAt, p.MollieMandateId })
                .ToListAsync(ct);
            var mandateId = mandates.MaxBy(p => p.CreatedAt)?.MollieMandateId
                // A customer who brought a mandate has no payment here yet.
                ?? await FindMandateAtMollieAsync(customerId, item.Id, ct);

            if (string.IsNullOrEmpty(mandateId))
            {
                LogSkippedNoMandate(item.Id);
                CountSkip("no_mandate");
                return;
            }

            // Set once Mollie has accepted the charge. A failure after that point is not a failed
            // payment: the payment exists, and reporting it as failed would have the consumer
            // chase a customer who paid.
            string? chargedPaymentId = null;
            decimal chargedAmount = 0;
            bool recorded = false;
            try
            {
                decimal gross = item.UnitPrice * item.Quantity;

                // An unpriced item is not a charge. UnitPrice starts at 0 by design -- pricing is
                // the consumer's -- so this is the item waiting to be priced, not an amount owed.
                // Without the guard it went to Mollie as 0.00, which Mollie rejects: the call
                // threw, the catch dispatched OrderPaymentFailed, and the item (never consumed)
                // came back every cycle forever. That reported a FAILED PAYMENT for something that
                // was never a payment, and it is the state the reconciliation pass above now
                // creates deliberately, so the guard is part of that change rather than an extra.
                //
                // Deliberately `gross`, NOT `net`: a priced item discounted to zero by a coupon is
                // a different question -- the customer arguably had their cycle -- and answering
                // it would silently redefine coupon semantics. Left exactly as it was; recorded as
                // an open item instead.
                if (gross <= 0m)
                {
                    LogSkippedNotPriced(item.Id);
                    CountSkip("unpriced");
                    return;
                }

                // The unit price and the quantity go in separately: both shipped handlers multiply
                // by quantity themselves, so passing the gross would apply the quantity twice.
                CouponDiscount discount = await _coupons.CalculateActiveDiscountAsync(
                    item.OwnerId, subscription.Name, item.UnitPrice, item.Quantity, ct);

                if (discount.Status == CouponDiscountStatus.DefinitionMissing)
                {
                    // Charging full price here is defensible; doing it silently is not.
                    LogCouponDefinitionMissing(discount.Code!, item.Id);
                }

                decimal net = gross - discount.Amount;

                // Only this library writes the column, so a value that will not parse means
                // something outside it changed the row. Charging without the metadata is the
                // lesser harm -- the money is still correct -- but doing it silently is not, so
                // the item is named and the charge goes ahead.
                if (!MetadataJson.TryDeserialise(item.Metadata, out var metadata))
                {
                    LogMetadataUnreadable(item.Id);
                }

                // Create a recurring payment via Mollie. A refusal is a failed charge, recorded as
                // the debt it is; before 0.6.0-beta.8 the item stayed unconsumed and was retried on
                // every pass without limit. Only a refusal counts (a 4xx answer: Mollie looked at
                // the request and created nothing). A timeout, a 5xx or a dropped connection says
                // nothing about whether the payment exists, so recording a debt for it could charge
                // the customer twice; those leave the item unconsumed for the next pass, as before.
                //
                // The Idempotency-Key makes a repeat of this charge return the first payment instead
                // of a second one, for one hour (Mollie's window): a retry after a timeout, and the
                // pass after a crash between this call and the save. It is derived from the item, so
                // every attempt for it sends the same key; the creation time keeps two databases
                // that share an API key (a test key used by several stages) from colliding on an id.
                // What is charged is part of it too: a charge that changed (another price, quantity
                // or mandate) must not be answered with the earlier payment and recorded as this
                // one. The gross, not the net: the coupon state changes when another instance
                // consumes it, and two instances charging the same item must send the same key.
                // The claim: the item is saved before it is charged, and its RowVersion makes that
                // save fail for every instance but the first that loaded the same version. The
                // others stop here, without a call to Mollie.
                //
                // The claim also marks the item as being charged. A pass that finds the mark on an
                // unconsumed item knows an earlier pass stopped after the claim -- a crash, a lost
                // answer, a failed save -- and may have charged. The Idempotency-Key covers a repeat
                // within Mollie's hour only, so that pass first looks for the payment at Mollie by the
                // reference the charge carries in its metadata, and records what it finds instead
                // of charging again.
                bool interrupted = IsChargingMark(item.MolliePaymentStatus) && item.MolliePaymentId is null;
                if (!interrupted)
                    item.MolliePaymentStatus = ChargingStatus; // an interrupted item keeps its failed-lookup count
                if (!await TryClaimAsync(item, ct))
                {
                    LogItemClaimedElsewhere(item.Id);
                    return;
                }

                var chargeMetadata = new Dictionary<string, string>(metadata ?? new Dictionary<string, string>())
                {
                    [ChargeMetadataKey] = ChargeReference(item),
                };

                PaymentResponse? recovered = null;
                if (interrupted)
                {
                    try
                    {
                        recovered = await _mollieClient.FindCustomerPaymentAsync(customerId, ChargeMetadataKey,
                            ChargeReference(item), item.ProcessAt!.Value.AddDays(-1), ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested && !MollieCredentialsRejectedException.IsRejection(ex))
                    {
                        // Without an answer the item stays marked and uncharged: a second charge is
                        // worse than a late one, and the next pass asks again.
                        LogInterruptedChargeUnresolved(item.Id, ex);
                        await CountFailedLookupAsync(item, customerId, ex, ct);
                        CountSkip("lookup_failed");
                        return;
                    }

                    if (recovered is not null)
                        LogInterruptedChargeFound(item.Id, recovered.Id);
                }

                // A cycle discounted to nothing has no payment: Mollie takes no amount of 0. The
                // cycle counts as delivered. Null from here on means exactly that.
                PaymentResponse? molliePayment;
                if (recovered is not null)
                {
                    molliePayment = recovered;

                    // What Mollie holds is what was charged; the price or coupon may have changed
                    // since the interrupted pass computed it.
                    if (recovered.Amount is { Value: var held } && held != net)
                    {
                        LogRecoveredAmountDiffers(item.Id, recovered.Id, held, net);
                        net = held;
                    }
                }
                else if (net <= 0m)
                {
                    molliePayment = null;
                }
                else
                try
                {
                    using (MollieIdempotency.Use(IdempotencyKey(item, customerId, mandateId, gross)))
                    {
                        try
                        {
                            molliePayment = await _mollieClient.CreateRecurringPaymentAsync(
                                customerId, mandateId, net,
                                item.Currency, item.Description,
                                _options.EffectiveWebhookUrl, chargeMetadata, ct);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested && IsTransient(ex))
                        {
                            // Retried at once, inside Mollie's window: the next pass is an hour away
                            // by default, when the key may already be forgotten.
                            LogChargeRetried(item.Id, ex);
                            molliePayment = await _mollieClient.CreateRecurringPaymentAsync(
                                customerId, mandateId, net,
                                item.Currency, item.Description,
                                _options.EffectiveWebhookUrl, chargeMetadata, ct);
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && MollieCredentialsRejectedException.IsRejection(ex))
                {
                    // Rejected before anything was charged: give the item back as it was.
                    item.MolliePaymentStatus = null;
                    await _db.SaveChangesAsync(ct);
                    throw;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsRefusal(ex))
                {
                    LogOrderItemProcessingFailed(item.Id, ex);
                    if (discount.Status == CouponDiscountStatus.Applied)
                    {
                        // The debt is the discounted amount, so the cycle of the coupon is spent
                        // on it; otherwise the next cycle would apply the same discount again.
                        await _coupons.ConsumeRedemptionAsync(item.OwnerId, subscription.Name, ct);
                    }

                    await RecordRefusedChargeAsync(item, subscription, net, now, ct);
                    return;
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && IsInFlight(ex))
                {
                    // Another request with this item's key is still running at Mollie: an instance
                    // that claimed the item after this one loaded it. That request records the
                    // charge; this one is not a failure and reports none.
                    LogChargeInFlight(item.Id);
                    CountSkip("in_flight");
                    return;
                }

                chargedPaymentId = molliePayment?.Id;
                chargedAmount = net;

                // Mark the item as processed
                item.MolliePaymentId = molliePayment?.Id;
                item.MolliePaymentStatus = molliePayment?.Status;
                item.ProcessedAt = now;

                // What was actually subtracted, so the charged amount is explainable from the row
                // rather than only from the Mollie payment and a log line. Set unconditionally:
                // writing it only when a coupon applied would leave the previous cycle's value
                // standing on an item that got no discount.
                item.Discount = discount.Amount;

                // The cycle start and a pending plan swap. A function, so a save that conflicts on
                // the subscription can apply them again to what is stored then.
                void ApplyCycle()
                {
                    subscription.CycleStartedAt = now;
                    if (!string.IsNullOrEmpty(subscription.NextPlan))
                    {
                        subscription.Plan = subscription.NextPlan;
                        subscription.NextPlan = null;
                    }
                }
                ApplyCycle();

                // Schedule the next OrderItem for the next billing cycle
                var nextItem = new OrderItem<TKey>
                {
                    SubscriptionId = subscription.Id,
                    OwnerId = item.OwnerId,
                    Description = item.Description,
                    Currency = item.Currency,
                    UnitPrice = item.UnitPrice,
                    Quantity = item.Quantity,
                    ProcessAt = now.AddDays(DefaultBillingIntervalDays),
                    // Inherited, which is what makes metadata survive every cycle rather than one.
                    Metadata = item.Metadata,
                    // Discount is deliberately NOT copied: it records what a past charge
                    // subtracted, and the next cycle's coupon state is computed when it is charged.
                };
                _db.OrderItems.Add(nextItem);

                // The charge as a payment row, so the webhook finds it: a later failure (a SEPA
                // debit returned, a card declined) makes the subscription past_due and the amount
                // payable through PayOutstandingAsync, as on MollieNative. Without the row the
                // webhook ignored every Managed charge. The tax rate stays unset: the engine charges
                // UnitPrice as stored and cannot know how much tax it contains.
                Payment<TKey>? payment = molliePayment is null ? null : new Payment<TKey>
                {
                    CreatedAt = _time.GetUtcNow(),
                    OwnerId = item.OwnerId,
                    SubscriptionId = subscription.Id,
                    MolliePaymentId = molliePayment.Id,
                    MollieMandateId = mandateId,
                    Status = molliePayment.Status ?? "open",
                    Amount = net,
                    Currency = item.Currency,
                    AmountNet = net,
                    TaxRatePercent = null, // unknown: this engine adds no tax
                };
                if (payment is not null)
                    _db.Payments.Add(payment);

                // The order header for what was just billed. Until now the library's only
                // `new Order<TKey>` was in ChargeBuilder, so the Managed engine created order
                // *items* and never a header: Number never set, ProcessedAt never set, the
                // order-processed event never dispatched, and the invoice seam with nothing to
                // receive.
                //
                // ONE ORDER PER CHARGE, not per run. Each item is charged with its own Mollie
                // payment, so an order that spanned several items could not name the payment that
                // settles it. "Grouping" would be the aspirational version of what the engine
                // actually does.
                //
                // The money columns mirror what was CHARGED, which is the only way the order and
                // the payment can be reconciled:
                //   Subtotal  gross, before the discount
                //   Total     net, which is what Mollie was asked for
                //   TotalDue  the same, until a webhook reports the payment paid
                //   Tax       0, deliberately -- see below
                //   CreditUsed 0, deliberately -- credit is a ledger nothing spends yet
                //
                // Tax is 0 and not `item.TaxAmount`: no billing path in this library adds tax to a
                // charge. TaxPercentage exists on the item and nothing applies it, so a non-zero
                // Tax here would describe money that was never collected and would make
                // Total != what the payment is for.
                var order = new Order<TKey>
                {
                    OwnerId = item.OwnerId,
                    Currency = item.Currency,
                    Subtotal = gross,
                    Tax = 0m,
                    Total = net,
                    TotalDue = net,
                    CreditUsed = 0m,
                    MolliePaymentId = molliePayment?.Id,
                    MolliePaymentStatus = molliePayment?.Status,
                    ProcessedAt = now,
                };
                _db.Orders.Add(order);
                // Through the navigation rather than the key, so one SaveChanges is enough: the
                // order has no Id until it is inserted.
                item.Order = order;

                if (!await SaveChargeAsync(item, subscription, payment is null ? [nextItem, order] : [nextItem, payment, order], ApplyCycle, ct))
                {
                    LogChargeRecordedElsewhere(item.Id);
                    return;
                }
                recorded = true;

                if (discount.Status == CouponDiscountStatus.Applied)
                {
                    LogCouponApplied(discount.Code!, gross, net, item.Id);

                    // Only after the charge is recorded: consuming first would spend a cycle of
                    // the coupon on a payment that threw, or on one another instance recorded.
                    // A failure here is logged, not reported as a failed payment: the charge stands.
                    try
                    {
                        await _coupons.ConsumeRedemptionAsync(item.OwnerId, subscription.Name, ct);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        LogCouponConsumeFailed(item.Id, ex);
                    }
                }

                // Only now does the order have an Id, which both the number and the event need.
                AssignOrderNumber(order);
                await _db.SaveChangesAsync(ct);

                // Through the outbox: a throwing handler is retried later instead of losing its
                // event. The payment event first, as the webhook will not report this status again.
                var outbox = new OutboxService<TKey>(_db, _eventDispatcher, _options.Outbox, _logger, _time);
                if (payment is not null)
                    await PaymentEvents.RecordIfFinalAsync(outbox, payment, subscription, ct);
                await outbox.RecordAsync(new OrderProcessed<TKey>(order.Id, item.OwnerId), $"OrderProcessed:{order.Id}", ct);
                await outbox.DispatchRecordedAsync(ct, afterCharge: true);
            }
            catch (Exception ex) when (ct.IsCancellationRequested && chargedPaymentId is not null && !recorded)
            {
                // Shutdown between the charge and its save: leave a trace, then stop as asked.
                LogChargedNotRecorded(item.Id, chargedPaymentId, ex);
                throw;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && chargedPaymentId is not null)
            {
                // Charged at Mollie. Never OrderPaymentFailed: the payment exists.
                await DiscardPendingAsync(ct);
                if (recorded)
                {
                    // A later step failed (order number, an OrderProcessed handler); the charge
                    // itself is stored.
                    LogStepAfterChargeFailed(item.Id, chargedPaymentId, ex);
                    return;
                }

                // Not stored: the item stays due. The next pass within Mollie's hour gets this
                // same payment back from the Idempotency-Key; later than that it charges again.
                LogChargedNotRecorded(item.Id, chargedPaymentId, ex);
                try
                {
                    await _eventDispatcher.DispatchAsync(new ChargeRecordingFailed<TKey>(
                        item.Id, item.SubscriptionId, chargedPaymentId, chargedAmount, item.Currency,
                        item.OwnerId), ct);
                }
                catch (Exception dispatchEx) when (!ct.IsCancellationRequested)
                {
                    LogChargeRecordingFailedDispatchFailed(item.Id, dispatchEx);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && !MollieCredentialsRejectedException.IsRejection(ex))
            {
                // Log and continue — don't let one failed item prevent processing of others.
                // The unprocessed item will be retried on the next cycle.
                LogOrderItemProcessingFailed(item.Id, ex);
                await DiscardPendingAsync(ct);
                await _eventDispatcher.DispatchAsync(
                    new OrderPaymentFailed<TKey>(
                        new Payment<TKey>
                        {
                            CreatedAt = _time.GetUtcNow(),
                            OwnerId = item.OwnerId,
                            SubscriptionId = item.SubscriptionId,
                            // Gross, deliberately: the discount is computed inside the try block,
                            // so a failure before that point has no net amount to report. Stating
                            // the list price is honest; inventing a net one would not be.
                            Amount = item.UnitPrice * item.Quantity,
                            Currency = item.Currency,
                            Status = "failed",
                        },
                        subscription,
                        item.OwnerId), ct);
                CountSkip("failed");
            }
    }

    /// <summary>
    /// A charge Mollie refused: the item is consumed and its successor scheduled exactly as after a
    /// charge, a failed payment row records the debt, and the subscription becomes past_due. The
    /// successor waits while it is past_due (only active subscriptions are charged), so nothing is
    /// retried: the customer settles through <see cref="PayOutstandingAsync"/>, and the dunning job
    /// reminds and finally cancels. Consuming the item is what keeps a settled debt from being
    /// charged a second time once the subscription is active again.
    /// </summary>
    private async Task RecordRefusedChargeAsync(OrderItem<TKey> item, Subscription<TKey> subscription,
        decimal net, DateTimeOffset now, CancellationToken ct)
    {
        item.ProcessedAt = now;
        item.MolliePaymentStatus = "failed";
        _db.OrderItems.Add(new OrderItem<TKey>
        {
            SubscriptionId = subscription.Id,
            OwnerId = item.OwnerId,
            Description = item.Description,
            Currency = item.Currency,
            UnitPrice = item.UnitPrice,
            Quantity = item.Quantity,
            ProcessAt = now.AddDays(DefaultBillingIntervalDays),
            Metadata = item.Metadata,
        });

        // No Mollie payment exists, but the column is required and unique: the item id makes the
        // value unique, and the prefix is not one Mollie uses, so no webhook ever matches it.
        var failedAt = _time.GetUtcNow();
        var failed = new Payment<TKey>
        {
            CreatedAt = _time.GetUtcNow(),
            OwnerId = item.OwnerId,
            SubscriptionId = subscription.Id,
            MolliePaymentId = $"{RefusedChargePrefix}{item.Id}",
            Status = "failed",
            Amount = net,
            Currency = item.Currency,
            AmountNet = net,
            TaxRatePercent = null, // unknown: this engine adds no tax
            FailedAt = failedAt,
        };
        _db.Payments.Add(failed);

        bool becamePastDue = subscription.Status == SubscriptionStatus.Active;
        if (becamePastDue)
        {
            subscription.Status = SubscriptionStatus.PastDue;
            subscription.PastDueSince = failedAt;
            subscription.DunningRemindersSent = 0;
        }

        await _db.SaveChangesAsync(ct);

        await _eventDispatcher.DispatchAsync(new OrderPaymentFailed<TKey>(failed, subscription, item.OwnerId), ct);
        if (becamePastDue)
        {
            bool neverPaid = !await _db.Payments.AnyAsync(
                p => p.SubscriptionId == subscription.Id && p.Status == "paid", ct);
            await _eventDispatcher.DispatchAsync(
                new SubscriptionPastDue<TKey>(subscription, failed, item.OwnerId) { NeverPaid = neverPaid }, ct);
        }
    }

    /// <summary>Order item status from its claim until the charge is recorded.</summary>
    internal const string ChargingStatus = "charging";

    /// <summary>
    /// Status after <see cref="ChargeLookupFailed{TKey}"/> was dispatched for the item. The item stays
    /// uncharged and later passes keep asking Mollie, without a second event.
    /// </summary>
    internal const string ChargingLookupReportedStatus = "charging:reported";

    /// <summary>
    /// The charging mark, with the number of failed lookups after an interruption: <c>charging</c>,
    /// <c>charging:&lt;n&gt;</c>, or <see cref="ChargingLookupReportedStatus"/>. Kept in the existing
    /// status column, so no schema change.
    /// </summary>
    private static bool IsChargingMark(string? status) =>
        status is not null && (status == ChargingStatus || status.StartsWith(ChargingStatus + ":", StringComparison.Ordinal));

    /// <summary>
    /// Counts a failed lookup on the item. At <see cref="CashierMollieOptions.ChargeLookupMaxAttempts"/>
    /// it dispatches <see cref="ChargeLookupFailed{TKey}"/>, once: the status that records it is
    /// saved before the dispatch, and a save another instance wins dispatches nothing.
    /// </summary>
    private async Task CountFailedLookupAsync(OrderItem<TKey> item, string customerId, Exception ex, CancellationToken ct)
    {
        if (item.MolliePaymentStatus == ChargingLookupReportedStatus)
            return;

        var failures = 1;
        if (item.MolliePaymentStatus is { } status && status.Length > ChargingStatus.Length + 1
            && int.TryParse(status.AsSpan(ChargingStatus.Length + 1), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var counted) && counted < int.MaxValue)
        {
            failures = counted + 1;
        }

        var report = failures >= Math.Max(1, _options.ChargeLookupMaxAttempts);
        item.MolliePaymentStatus = report
            ? ChargingLookupReportedStatus
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{ChargingStatus}:{failures}");
        try
        {
            if (!await TryClaimAsync(item, ct))
                return;
        }
        catch (Exception saveEx) when (!ct.IsCancellationRequested)
        {
            await DiscardPendingAsync(ct);
            LogFailedLookupNotCounted(item.Id, saveEx);
            return;
        }

        if (!report)
            return;

        LogChargeLookupGivenUp(item.Id, failures);
        try
        {
            await _eventDispatcher.DispatchAsync(new ChargeLookupFailed<TKey>(
                item.Id, item.SubscriptionId, customerId, failures,
                LookupError(ex), item.OwnerId), ct);
        }
        catch (Exception dispatchEx) when (!ct.IsCancellationRequested)
        {
            LogChargeLookupFailedDispatchFailed(item.Id, dispatchEx);
        }
    }

    /// <summary>
    /// The exception's type and the start of its message, for <see cref="ChargeLookupFailed{TKey}.Error"/>.
    /// Bounded: handlers forward it to alerting, and a client's message can carry a whole API response.
    /// The full exception is in the Error log of every failed pass.
    /// </summary>
    internal static string LookupError(Exception ex)
    {
        var text = $"{ex.GetType().FullName}: {ex.Message}";
        return text.Length <= MaxLookupErrorLength ? text : string.Concat(text.AsSpan(0, MaxLookupErrorLength - 1), "…");
    }

    internal const int MaxLookupErrorLength = 200;

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId}: Mollie could not be asked about the interrupted charge {Attempts} times; dispatching ChargeLookupFailed")]
    private partial void LogChargeLookupGivenUp(long orderItemId, int attempts);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId}: dispatching ChargeLookupFailed failed")]
    private partial void LogChargeLookupFailedDispatchFailed(long orderItemId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order item {OrderItemId}: the failed lookup could not be counted")]
    private partial void LogFailedLookupNotCounted(long orderItemId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Subscription {SubscriptionId} is created, but dispatching SubscriptionCreated failed")]
    private partial void LogCreatedEventFailed(long subscriptionId, Exception ex);

    /// <summary>Metadata key every Managed cycle charge carries at Mollie; reserved.</summary>
    public const string ChargeMetadataKey = "cashier_order_item";

    /// <summary>The item's reference in <see cref="ChargeMetadataKey"/>: id and creation time, as in the Idempotency-Key.</summary>
    internal static string ChargeReference(OrderItem<TKey> item) => string.Create(
        System.Globalization.CultureInfo.InvariantCulture, $"{item.Id}-{item.CreatedAt.ToUnixTimeMilliseconds()}");

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order item {OrderItemId}: an earlier charge was interrupted and Mollie holds its payment {PaymentId}; recording it instead of charging again")]
    private partial void LogInterruptedChargeFound(long orderItemId, string paymentId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order item {OrderItemId}: recovered payment {PaymentId} holds {Held}, not the {Computed} computed now; recording what Mollie holds")]
    private partial void LogRecoveredAmountDiffers(long orderItemId, string paymentId, decimal held, decimal computed);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId}: an earlier charge was interrupted and Mollie could not be asked whether it went through; not charging it now")]
    private partial void LogInterruptedChargeUnresolved(long orderItemId, Exception ex);

    /// <summary>Prefix of the payment id recorded for a charge Mollie refused to create.</summary>
    internal const string RefusedChargePrefix = "refused_";

    internal static string IdempotencyKey(OrderItem<TKey> item, string customerId, string mandateId, decimal gross)
    {
        var charge = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{customerId}|{mandateId}|{item.Currency}|{gross:0.00}");
        var hash = Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(charge)), 0, 8);
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"cashier-item-{item.Id}-{item.CreatedAt.ToUnixTimeMilliseconds()}-{hash}");
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Charge for order item {OrderItemId} failed without a verdict from Mollie; retrying once with the same idempotency key")]
    private partial void LogChargeRetried(long orderItemId, Exception ex);

    // 429 is "try again later", not a verdict on the payment.
    // 408 leaves open whether the request arrived.
    // 409 is not a verdict: Mollie answers it while a request with the same Idempotency-Key is
    // still being processed, and that request may yet create the payment.
    internal static bool IsRefusal(Exception ex) => ex switch
    {
        _ when MollieCredentialsRejectedException.IsRejection(ex) => false,
        Mollie.Api.Client.MollieApiException { Details.Status: >= 400 and < 500 and not 408 and not 409 and not 429 } => true,
        Testing.FakeMollieException { Status: >= 400 and < 500 and not 408 and not 409 and not 429 } => true,
        _ => false,
    };

    // Worth repeating at once: the answer was lost or Mollie failed. Not 429 (repeating at once is
    // what it asks you not to do) and not 409 (the first request is still running).
    private static bool IsInFlight(Exception ex) => ex switch
    {
        Mollie.Api.Client.MollieApiException { Details.Status: 409 } => true,
        Testing.FakeMollieException { Status: 409 } => true,
        _ => false,
    };

    /// <summary>Saves the item unchanged but for its RowVersion; false if another instance saved it first.</summary>
    private async Task<bool> TryClaimAsync(OrderItem<TKey> item, CancellationToken ct)
    {
        _db.Entry(item).Property(i => i.UpdatedAt).IsModified = true;
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException ex) when (ex.Entries.All(e => ReferenceEquals(e.Entity, item)))
        {
            // Reloaded, so the context holds what the other instance stored. (Detaching it was
            // also measured harmless: with snapshot tracking an unchanged collection is not
            // rescanned for it. ManagedClaimTests pins the outcome with two lost claims.)
            await _db.Entry(item).ReloadAsync(ct);
            return false;
        }
    }

    /// <summary>
    /// Saves a charge. A failed save can mean another instance claimed the item after this one did
    /// (it loaded the item between this claim and this save). If that instance recorded the
    /// charge, everything pending here is discarded and false returned; both sent the same
    /// Idempotency-Key, so Mollie holds one payment, and the database reports it either as a
    /// concurrency conflict or as the unique Mollie payment id. Otherwise a concurrency conflict
    /// is saved once more: the item with this charge over the other instance's claim, the
    /// subscription reloaded with <paramref name="reapply"/> applied to what is stored (so a status
    /// a webhook set in between stays). Any other conflict or error is thrown.
    /// </summary>
    private async Task<bool> SaveChargeAsync(OrderItem<TKey> item, Subscription<TKey> subscription,
        object[] added, Action reapply, CancellationToken ct)
    {
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex)
        {
            var stored = await _db.Entry(item).GetDatabaseValuesAsync(ct);
            if (stored is null || stored.GetValue<DateTimeOffset?>(nameof(OrderItem<TKey>.ProcessedAt)) is not null)
            {
                // Only what this charge changed. The references to the new rows go first: a
                // detached entity still reachable from a tracked one is attached again. Without
                // change detection: the failed insert can leave generated keys on the new rows,
                // which detection would read as a key change and throw.
                var detect = _db.ChangeTracker.AutoDetectChangesEnabled;
                _db.ChangeTracker.AutoDetectChangesEnabled = false;
                try
                {
                    item.Order = null;
                    foreach (var entity in added)
                    {
                        if (entity is OrderItem<TKey> created)
                            subscription.OrderItems.Remove(created);
                        _db.Entry(entity).State = EntityState.Detached;
                    }
                    await _db.Entry(item).ReloadAsync(ct);
                    await _db.Entry(subscription).ReloadAsync(ct);
                }
                finally
                {
                    _db.ChangeTracker.AutoDetectChangesEnabled = detect;
                }
                return false;
            }

            if (ex is not DbUpdateConcurrencyException)
                throw;
            foreach (var entry in ex.Entries)
            {
                if (ReferenceEquals(entry.Entity, item))
                {
                    var current = await entry.GetDatabaseValuesAsync(ct);
                    if (current is null)
                        throw; // the item was deleted under the charge; the pass logs it
                    entry.OriginalValues.SetValues(current);
                    entry.Property(nameof(IHasConcurrencyToken.RowVersion)).CurrentValue =
                        current[nameof(IHasConcurrencyToken.RowVersion)];
                }
                else if (ReferenceEquals(entry.Entity, subscription))
                {
                    await entry.ReloadAsync(ct);
                    if (entry.State == EntityState.Detached)
                        throw; // the subscription was deleted under the charge
                    reapply();
                }
                else
                {
                    throw;
                }
            }
            await _db.SaveChangesAsync(ct);
            return true;
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        HttpRequestException or TimeoutException or TaskCanceledException => true,
        Mollie.Api.Client.MollieApiException { Details.Status: >= 500 } => true,
        Testing.FakeMollieException { Status: >= 500 } => true,
        _ => false,
    };

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId} was charged and recorded, but consuming its coupon cycle failed")]
    private partial void LogCouponConsumeFailed(long orderItemId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping order item {OrderItemId}: subscription is null or not active")]
    private partial void LogSkippedInactiveSubscription(long orderItemId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping order item {OrderItemId}: no Mollie customer ID")]
    private partial void LogSkippedNoCustomer(long orderItemId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order {OrderId} has no number: OrderNumberFormat is not a usable format string")]
    private partial void LogOrderNumberFormatInvalid(long orderId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order {OrderId} has no number: OrderNumberFormat produced {Length} characters "
            + "and the column holds 50")]
    private partial void LogOrderNumberTooLong(long orderId, int length);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Scheduled a missing first order item for subscription {SubscriptionId}: it was "
            + "active with no order items, which happens when the first-payment flow activated it")]
    private partial void LogScheduledMissingFirstItem(long subscriptionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Skipping order item {OrderItemId}: it still has the default price of 0, so "
            + "there is nothing to charge. Set UnitPrice before it falls due")]
    private partial void LogSkippedNotPriced(long orderItemId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Skipping order item {OrderItemId}: another instance claimed it first")]
    private partial void LogItemClaimedElsewhere(long orderItemId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order item {OrderItemId}: a charge with the same idempotency key is still running at Mollie; left to it")]
    private partial void LogChargeInFlight(long orderItemId);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Order item {OrderItemId}: another instance recorded the charge first; nothing saved here")]
    private partial void LogChargeRecordedElsewhere(long orderItemId);

    /// <summary>
    /// After a failed item: drops what its save left pending in the shared context, so the next
    /// item's save does not write it again (and fail with it, reporting a failure for an item that
    /// was never charged). New rows are detached, changed ones reloaded, or reset if the database
    /// cannot be read either.
    /// </summary>
    private async Task DiscardPendingAsync(CancellationToken ct)
    {
        var pending = _db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();
        var detect = _db.ChangeTracker.AutoDetectChangesEnabled;
        _db.ChangeTracker.AutoDetectChangesEnabled = false;
        try
        {
            foreach (var entry in pending.Where(e => e.State == EntityState.Added))
                entry.State = EntityState.Detached;
            foreach (var entry in pending.Where(e => e.State != EntityState.Detached))
            {
                try
                {
                    await entry.ReloadAsync(ct);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    entry.State = EntityState.Unchanged;
                }
            }
        }
        finally
        {
            _db.ChangeTracker.AutoDetectChangesEnabled = detect;
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId} was charged at Mollie as {MolliePaymentId}, but recording it failed")]
    private partial void LogChargedNotRecorded(long orderItemId, string molliePaymentId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId} was charged as {MolliePaymentId} and recorded, but a later step failed")]
    private partial void LogStepAfterChargeFailed(long orderItemId, string molliePaymentId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Order item {OrderItemId}: dispatching ChargeRecordingFailed failed")]
    private partial void LogChargeRecordingFailedDispatchFailed(long orderItemId, Exception ex);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipping order item {OrderItemId}: no valid mandate found")]
    private partial void LogSkippedNoMandate(long orderItemId);

    /// <summary>
    /// <c>cashier.billing.skipped</c> on the meter <c>CashierMollie</c>: one count per run for every
    /// due item that was not billed, and for every active subscription with nothing left to bill,
    /// tagged with the <c>reason</c>.
    /// </summary>
    private static readonly Counter<long> SkippedCounter =
        new Meter("CashierMollie").CreateCounter<long>("cashier.billing.skipped");

    private static void CountSkip(string reason) =>
        SkippedCounter.Add(1, new KeyValuePair<string, object?>("reason", reason));

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Subscription {SubscriptionId} is active but has no pending order item: it will not be billed")]
    private partial void LogNoPendingItem(long subscriptionId);

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "Mollie rejected the API key (or an unsigned call) at order item {OrderItemId}: "
            + "nothing was charged, the billing run stops")]
    private partial void LogCredentialsRejected(long orderItemId, Exception ex);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to process order item {OrderItemId}")]
    private partial void LogOrderItemProcessingFailed(long orderItemId, Exception exception);

    [LoggerMessage(Level = LogLevel.Information,
        Message = "Coupon {Code} reduced order item {OrderItemId} from {Gross} to {Net}")]
    private partial void LogCouponApplied(string code, decimal gross, decimal net, long orderItemId);

    // A redemption whose definition is gone. Warning rather than information: the customer is
    // The argument is the id itself, not a formatted string: the generated method checks IsEnabled
    // only after its arguments have been evaluated (CA1873).
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Order item {OrderItemId} has metadata that could not be read back as JSON; "
            + "charging without it")]
    private partial void LogMetadataUnreadable(long orderItemId);

    // charged full price while holding a coupon, and nobody finds that by reading a total.
    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Coupon {Code} is redeemed for order item {OrderItemId} but its definition is no "
            + "longer available from the coupon repository; charging the full amount")]
    private partial void LogCouponDefinitionMissing(string code, long orderItemId);
}
