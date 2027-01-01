using System.ComponentModel.DataAnnotations;

namespace CashierMollie.Models;

/// <summary>
/// Represents a subscription owned by a billable entity.
/// Mapped to the "cashier_subscriptions" table.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public class Subscription<TKey> : IHasTimestamps, IHasConcurrencyToken where TKey : IEquatable<TKey>
{
    /// <summary>Auto-increment primary key.</summary>
    [Key]
    public long Id { get; set; }

    /// <summary>Foreign key to the billable owner.</summary>
    [Required]
    public TKey OwnerId { get; set; } = default!;

    /// <summary>
    /// The subscription <i>slot</i> for this owner -- not a display name. It exists to let one owner
    /// hold several concurrent subscriptions side by side, and is what you pass to
    /// <c>Subscribed(name)</c> to ask about a specific one. Defaults to <c>"default"</c>.
    /// </summary>
    /// <remarks>
    /// Consumers typically map their <b>product</b> here and the <b>tier</b> to <see cref="Plan"/>
    /// (e.g. <c>Name = "acme-app"</c>, <c>Plan = "pro-monthly"</c>), which matches the intent:
    /// one subscription per product per owner, priced by plan. Pick a stable machine identifier --
    /// this value is matched literally, so changing it orphans the existing subscription.
    /// </remarks>
    [Required]
    [MaxLength(255)]
    public string Name { get; set; } = "default";

    /// <summary>
    /// The priced plan this subscription runs on (e.g. <c>"pro-monthly"</c>) -- the "what is being
    /// charged", as opposed to <see cref="Name"/>, which is the "which of my subscriptions".
    /// Changing it is what <c>Swap()</c> does.
    /// </summary>
    [Required]
    [MaxLength(255)]
    public string Plan { get; set; } = default!;

    /// <summary>The next plan to swap to at the end of the current billing cycle (null if no swap pending).</summary>
    [MaxLength(255)]
    public string? NextPlan { get; set; }

    /// <summary>The Mollie subscription ID (e.g. "sub_xxx"), set after the subscription is created on Mollie.</summary>
    [MaxLength(255)]
    public string? MollieSubscriptionId { get; set; }

    /// <summary>The Mollie customer ID associated with this subscription.</summary>
    [MaxLength(255)]
    public string? MollieCustomerId { get; set; }

    /// <summary>Current status: active, cancelled, past_due, pending, or paused. See <see cref="SubscriptionStatus"/>.</summary>
    [Required]
    [MaxLength(50)]
    public string Status { get; set; } = SubscriptionStatus.Active;

    /// <summary>Subscription quantity (for quantity-based billing).</summary>
    public int? Quantity { get; set; }

    /// <summary>
    /// <c>Managed</c> only: the metadata given at creation, as the JSON Mollie stores. A first
    /// order item scheduled after a checkout takes it from here.
    /// </summary>
    public string? Metadata { get; set; }

    /// <summary>
    /// Net price per cycle that Mollie charges from the next payment on, as resolved by
    /// <see cref="Interfaces.IPlanPriceResolver{TKey}"/>. Null for subscriptions created before
    /// 0.6.0 or without a price (mandate-only); the MollieNative engine registers nothing at
    /// Mollie for those, exactly as before.
    /// </summary>
    public decimal? PriceNet { get; set; }

    /// <summary>Tax rate in percent belonging to <see cref="PriceNet"/>.</summary>
    public decimal? TaxRatePercent { get; set; }

    /// <summary>Statement text sent to Mollie with the subscription.</summary>
    [MaxLength(255)]
    public string? Description { get; set; }

    /// <summary>
    /// Net value of the paid cycle that began at <see cref="CycleStartedAt"/>: what an upgrade
    /// credits pro rata. Null while no cycle has been paid, for example during a trial.
    /// </summary>
    public decimal? CycleValueNet { get; set; }

    /// <summary>The subscription that replaced this one in an upgrade, or null.</summary>
    public long? ReplacedBySubscriptionId { get; set; }

    /// <summary>
    /// Day of the month Mollie charges a monthly subscription on: the day of the start date it was
    /// registered with (0.6.0). A cycle ends on this day of the next month, or on the month's last
    /// day where the month is shorter, however late a payment arrived. Null before registration;
    /// the day the cycle started is used then.
    /// </summary>
    public int? CycleAnchorDay { get; set; }

    /// <summary>Optimistic concurrency token, incremented on each update.</summary>
    [ConcurrencyCheck]
    public uint RowVersion { get; set; }

    /// <summary>When the trial period ends, or null if no trial.</summary>
    public DateTimeOffset? TrialEndsAt { get; set; }

    /// <summary>When the subscription ends (set on cancellation), or null if active indefinitely.</summary>
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>When the current billing cycle started.</summary>
    public DateTimeOffset? CycleStartedAt { get; set; }

    /// <summary>
    /// When the subscription became <c>past_due</c>; null while it is not. The dunning schedule
    /// (<see cref="DunningOptions"/>) and the grace period of
    /// <see cref="Interfaces.ICashierService{TKey}.HasAccess"/> count from here. A <c>past_due</c>
    /// row from before 0.6.0 has none until the dunning job fills it in from its oldest
    /// outstanding payment; until then it has no access (fail-closed).
    /// </summary>
    public DateTimeOffset? PastDueSince { get; set; }

    /// <summary>How many dunning reminders were dispatched for the current <see cref="PastDueSince"/>.</summary>
    public int DunningRemindersSent { get; set; }

    /// <summary>When this record was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this record was last updated.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Order items associated with this subscription.</summary>
    public ICollection<OrderItem<TKey>> OrderItems { get; set; } = new List<OrderItem<TKey>>();

    /// <summary>Returns true if the subscription is active and has not ended, by the system clock.</summary>
    public bool IsActive() => IsActive(DateTimeOffset.UtcNow);

    /// <summary>Returns true if the subscription is active and has not ended at <paramref name="now"/>.</summary>
    public bool IsActive(DateTimeOffset now) =>
        Status == SubscriptionStatus.Active && !IsEnded(now);

    /// <summary>Returns true if the subscription has an end date set (i.e. has been cancelled).</summary>
    public bool IsCancelled() =>
        EndsAt.HasValue;

    /// <summary>
    /// Returns true if the subscription is cancelled but the end date is still in the future, by the
    /// system clock.
    /// </summary>
    public bool OnGracePeriod() => OnGracePeriod(DateTimeOffset.UtcNow);

    /// <summary>Returns true if the subscription is cancelled and ends after <paramref name="now"/>.</summary>
    public bool OnGracePeriod(DateTimeOffset now) =>
        IsCancelled() && EndsAt > now;

    /// <summary>Returns true if the subscription is currently within its trial period, by the system clock.</summary>
    public bool OnTrial() => OnTrial(DateTimeOffset.UtcNow);

    /// <summary>Returns true if the trial period ends after <paramref name="now"/>.</summary>
    public bool OnTrial(DateTimeOffset now) =>
        TrialEndsAt.HasValue && TrialEndsAt > now;

    /// <summary>Returns true if the subscription's end date has passed, by the system clock.</summary>
    public bool IsEnded() => IsEnded(DateTimeOffset.UtcNow);

    /// <summary>Returns true if the subscription has ended at <paramref name="now"/>.</summary>
    public bool IsEnded(DateTimeOffset now) =>
        EndsAt.HasValue && EndsAt <= now;
}

/// <summary>
/// String constants for subscription statuses stored in the database.
/// </summary>
public static class SubscriptionStatus
{
    /// <summary>The subscription is active and billing normally.</summary>
    public const string Active = "active";
    /// <summary>The subscription has been cancelled (may still be in grace period).</summary>
    public const string Cancelled = "cancelled";
    /// <summary>The subscription payment is past due.</summary>
    public const string PastDue = "past_due";
    /// <summary>The subscription is pending (awaiting first payment / mandate creation).</summary>
    public const string Pending = "pending";
    /// <summary>The subscription is paused.</summary>
    public const string Paused = "paused";
}
