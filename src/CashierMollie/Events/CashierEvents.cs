using CashierMollie.Models;

namespace CashierMollie.Events;

// ── Existing events ─────────────────────────────────────────────────

/// <summary>Dispatched when a payment has been successfully processed.</summary>
public record OrderPaymentPaid<TKey>(Payment<TKey> Payment, Subscription<TKey>? Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when a payment attempt has failed, been canceled, or expired.</summary>
public record OrderPaymentFailed<TKey>(Payment<TKey> Payment, Subscription<TKey>? Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when a new subscription is activated (either immediately or after first payment).</summary>
public record SubscriptionCreated<TKey>(Subscription<TKey> Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched when a subscription is cancelled. A subscription cancelled while <c>past_due</c> keeps
/// that status here (and still owes its outstanding amount); every other one is <c>cancelled</c>.
/// </summary>
public record SubscriptionCancelled<TKey>(Subscription<TKey> Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when a cancelled subscription is resumed during its grace period.</summary>
public record SubscriptionResumed<TKey>(Subscription<TKey> Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when a subscription's plan is changed.</summary>
public record SubscriptionPlanSwapped<TKey>(Subscription<TKey> Subscription, string OldPlan, string NewPlan, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched when <see cref="Interfaces.ICashierService{TKey}.UpgradeAsync"/> has replaced
/// subscriptions with a new one. Carries the full calculation for the invoice.
/// </summary>
public record SubscriptionUpgraded<TKey>(UpgradeResult<TKey> Result, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched when a cycle payment failed and the subscription is now <c>past_due</c>: not active
/// until the outstanding amount is paid (see <see cref="Interfaces.ICashierService{TKey}.PayOutstandingAsync"/>).
/// <c>past_due</c> means "a priced payment is unpaid", not "the customer was dunned": a
/// subscription created from an existing mandate is active at once, so its very first debit can
/// fail too. <see cref="NeverPaid"/> tells that case apart.
/// </summary>
public record SubscriptionPastDue<TKey>(Subscription<TKey> Subscription, Payment<TKey> FailedPayment, TKey OwnerId)
    where TKey : IEquatable<TKey>
{
    /// <summary>
    /// True when no payment of this subscription was ever paid: the first debit failed. A consumer
    /// may treat that as a sign-up that did not go through rather than as a debt to dun.
    /// </summary>
    public bool NeverPaid { get; init; }
}

/// <summary>Dispatched when the last outstanding amount of a <c>past_due</c> subscription was paid
/// and it is active again.</summary>
public record SubscriptionPaymentRecovered<TKey>(Subscription<TKey> Subscription, Payment<TKey> Payment, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched by the dunning job (<see cref="DunningOptions"/>) on each reminder day while a
/// subscription is <c>past_due</c>. Carries no checkout link on purpose: creating one would create a
/// Mollie payment for every reminder. Link to a page of your own that calls
/// <see cref="Interfaces.ICashierService{TKey}.PayOutstandingAsync"/>.
/// </summary>
/// <param name="Subscription">The past_due subscription.</param>
/// <param name="OldestOutstanding">The oldest unpaid payment: what the next checkout settles.</param>
/// <param name="OutstandingTotal">Sum of all unpaid payments of the subscription.</param>
/// <param name="DaysPastDue">Whole days since <see cref="Subscription{TKey}.PastDueSince"/>.</param>
/// <param name="ReminderNumber">1 for the first reminder, 2 for the second, and so on.</param>
/// <param name="AccessEnded">True once the grace period is over: the customer has no access until paid.</param>
/// <param name="OwnerId">The owner.</param>
public record DunningReminderDue<TKey>(Subscription<TKey> Subscription, Payment<TKey> OldestOutstanding,
    decimal OutstandingTotal, int DaysPastDue, int ReminderNumber, bool AccessEnded, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched by the dunning job when a <c>past_due</c> subscription reached
/// <see cref="DunningOptions.CancelAfterDays"/> and was cancelled at Mollie. It stays
/// <c>past_due</c> with an end date: the debt remains payable through
/// <see cref="Interfaces.ICashierService{TKey}.PayOutstandingAsync"/>, and paying it does not
/// restart the subscription. <see cref="SubscriptionCancelled{TKey}"/> is dispatched as well.
/// </summary>
public record SubscriptionCancelledForNonPayment<TKey>(Subscription<TKey> Subscription,
    decimal OutstandingTotal, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Subscription events ─────────────────────────────────────────────

/// <summary>Dispatched when a subscription's quantity is updated.</summary>
public record SubscriptionQuantityUpdated<TKey>(Subscription<TKey> Subscription, int OldQuantity, int NewQuantity, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Payment events ──────────────────────────────────────────────────

/// <summary>
/// RESERVED — no service dispatches this event; registering a handler has no effect.
/// Intended meaning: a payment fails due to an invalid or revoked mandate.
/// </summary>
[Obsolete("Never raised: no code path in CashierMollie dispatches this event, so a handler for it never runs. Handle OrderPaymentFailed<TKey> instead.")]
public record OrderPaymentFailedDueToInvalidMandate<TKey>(Payment<TKey> Payment, Subscription<TKey>? Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when the first payment (mandate creation) succeeds.</summary>
public record FirstPaymentPaid<TKey>(Payment<TKey> Payment, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when the first payment (mandate creation) fails.</summary>
public record FirstPaymentFailed<TKey>(Payment<TKey> Payment, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Mandate events ──────────────────────────────────────────────────

/// <summary>
/// RESERVED — no service dispatches this event; registering a handler has no effect.
/// Intended meaning: a billable entity's mandate is updated to a new one.
/// </summary>
[Obsolete("Never raised: no code path in CashierMollie dispatches this event, so a handler for it never runs. Read the current mandate id from your billable entity instead.")]
public record MandateUpdated<TKey>(string? OldMandateId, string NewMandateId, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when a billable entity's mandate is cleared (removed).</summary>
public record MandateCleared<TKey>(string MandateId, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Coupon events ───────────────────────────────────────────────────

/// <summary>Dispatched when a coupon is applied to a subscription.</summary>
public record CouponApplied<TKey>(string CouponCode, Subscription<TKey> Subscription, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Credit / Balance events ─────────────────────────────────────────

/// <summary>Dispatched when credit is added to a billable entity's balance.</summary>
public record CreditAdded<TKey>(decimal Amount, string Currency, string? Description, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>Dispatched when credit is consumed from a billable entity's balance during payment.</summary>
public record CreditApplied<TKey>(decimal Amount, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// RESERVED — no service dispatches this event; registering a handler has no effect.
/// Intended meaning: a billable entity's balance becomes stale (e.g. unused for too long).
/// </summary>
[Obsolete("Never raised: no code path in CashierMollie dispatches this event, so a handler for it never runs. Query ICreditService<TKey>.GetBalanceAsync on your own schedule instead.")]
public record BalanceTurnedStale<TKey>(decimal Balance, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Refund events ───────────────────────────────────────────────────

/// <summary>Dispatched when a refund is initiated for a payment.</summary>
public record RefundInitiated<TKey>(Payment<TKey> Payment, decimal Amount, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// RESERVED — no service dispatches this event; registering a handler has no effect.
/// Intended meaning: a refund has been successfully processed.
/// </summary>
[Obsolete("Never raised: no code path in CashierMollie dispatches this event, so a handler for it never runs. Use the result of IRefundService<TKey>.RefundAsync or handle RefundInitiated<TKey> instead; later status changes at Mollie are not reported.")]
public record RefundProcessed<TKey>(Payment<TKey> Payment, decimal Amount, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// RESERVED — no service dispatches this event; registering a handler has no effect.
/// Intended meaning: a refund attempt has failed.
/// </summary>
[Obsolete("Never raised: no code path in CashierMollie dispatches this event, so a handler for it never runs. Handle the exception thrown by IRefundService<TKey>.RefundAsync instead; later status changes at Mollie are not reported.")]
public record RefundFailed<TKey>(Payment<TKey> Payment, decimal Amount, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Chargeback events ───────────────────────────────────────────────

/// <summary>Dispatched when a chargeback is received for a payment.</summary>
public record ChargebackReceived<TKey>(Payment<TKey> Payment, decimal Amount, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

// ── Order events ────────────────────────────────────────────────────

/// <summary>Dispatched when a new order is created.</summary>
public record OrderCreated<TKey>(long OrderId, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched when an order has been billed: the Managed engine charged an order item and wrote
/// the order header for it. Carries the order id, so a handler can load the order and its items.
/// </summary>
/// <remarks>
/// Reserved until 0.5.0, because nothing created an order header outside one-off charges. A
/// handler registered before that never ran.
/// </remarks>
public record OrderProcessed<TKey>(long OrderId, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched by the <c>Managed</c> engine when Mollie accepted a charge for an order item and
/// storing it locally failed. The payment exists at Mollie (<paramref name="MolliePaymentId"/>),
/// the order item is still due, and no <see cref="OrderPaymentFailed{TKey}"/> is dispatched for
/// it. A pass within Mollie's one-hour idempotency window gets the same payment back and records
/// it; a later pass charges again. Alert an operator on it and reconcile against Mollie.
/// At least once: a save that fails after the database committed (a dropped connection) also
/// dispatches it, so check the payment id against your records. Not dispatched when the pass is
/// cancelled; that case is only logged.
/// </summary>
/// <param name="OrderItemId">The order item that was charged.</param>
/// <param name="SubscriptionId">Its subscription.</param>
/// <param name="MolliePaymentId">The payment Mollie created.</param>
/// <param name="Amount">The amount charged (after any coupon discount).</param>
/// <param name="Currency">ISO 4217 currency of <paramref name="Amount"/>.</param>
/// <param name="OwnerId">The billable owner.</param>
public record ChargeRecordingFailed<TKey>(long OrderItemId, long SubscriptionId, string MolliePaymentId,
    decimal Amount, string Currency, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// Dispatched by the <c>Managed</c> engine when a cycle charge was interrupted (the process stopped
/// between Mollie's answer and the save) and Mollie could not be asked whether the payment exists,
/// <see cref="CashierMollieOptions.ChargeLookupMaxAttempts"/> passes in a row. The item stays due and
/// is not charged while the answer is missing, so the cycle is unbilled until someone looks: check
/// the customer's payments at Mollie for metadata <c>cashier_order_item</c>. Later passes keep
/// asking and dispatch it no more. Typical causes: a custom <c>IMollieClientService</c> without
/// <c>FindCustomerPaymentAsync</c>, a deleted Mollie customer. Dispatched directly, not through the
/// outbox: a throwing handler is logged and the event is not repeated.
/// </summary>
/// <param name="OrderItemId">The order item whose charge was interrupted.</param>
/// <param name="SubscriptionId">Its subscription.</param>
/// <param name="MollieCustomerId">The Mollie customer the lookup asked about.</param>
/// <param name="Attempts">Failed lookups in a row.</param>
/// <param name="Error">Type and message of the last lookup's exception, cut to 200 characters (the
/// full exception is logged).</param>
/// <param name="OwnerId">The billable owner.</param>
public record ChargeLookupFailed<TKey>(long OrderItemId, long SubscriptionId, string MollieCustomerId,
    int Attempts, string Error, TKey OwnerId)
    where TKey : IEquatable<TKey>;

/// <summary>
/// RESERVED — no service dispatches this event; registering a handler has no effect.
/// Intended meaning: an invoice becomes available for an order.
/// </summary>
[Obsolete("Never raised: no code path in CashierMollie dispatches this event, so a handler for it never runs. Create the invoice in your own OrderPaymentPaid<TKey> handler instead.")]
public record OrderInvoiceAvailable<TKey>(long OrderId, TKey OwnerId)
    where TKey : IEquatable<TKey>;
