namespace CashierMollie;

/// <summary>
/// Configuration options for CashierMollie.
/// Bound from the "CashierMollie" section in appsettings.json.
/// </summary>
public class CashierMollieOptions
{
    /// <summary>The configuration section name in appsettings.json.</summary>
    public const string SectionName = "CashierMollie";

    /// <summary>
    /// NOT READ BY THIS LIBRARY — the Mollie client is authenticated by your own AddMollieApi()
    /// call, not from here. A declared configuration slot rather than a dead one: consumers bind
    /// this section and read the key themselves, and at least one uses it as the switch deciding
    /// whether billing is wired at all, fed from a secret store in deployed environments. Do not
    /// remove it from your configuration on the strength of this line — check your own wiring
    /// first; rotating it may be the only rotation there is.
    /// Intended meaning: the Mollie API key (live_xxx or test_xxx).
    /// </summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// NOT READ BY THIS LIBRARY — no request it sends carries a locale, so a value here changes
    /// nothing in its behaviour. A consumer binding this section could still read it itself.
    /// Intended meaning: locale for Mollie checkout pages (e.g. "de_DE", "en_US", "nl_NL").
    /// </summary>
    // Maintainers: if this is ever wired through to Mollie, change this default to string.Empty
    // in the SAME commit and send nothing when it is empty. Today the field is never sent, so
    // Mollie picks the locale itself; wiring it while this default stands would force German
    // checkout pages on every consumer who never configured anything. The default is the fallback
    // for the uninformed caller, not the desired state -- wiring without that change IS the
    // regression. Not in the XML summary above on purpose: this is addressed to whoever edits the
    // property, not to the consumers who read the shipped documentation.
    [Obsolete("Never read: no request sent by CashierMollie carries a locale, so Mollie chooses the checkout language itself. Remove the CashierMollie:Locale setting.")]
    public string Locale
    {
        get => _locale ?? "de_DE";
        set => _locale = value;
    }

    private string? _locale;

    internal bool IsLocaleSet => _locale is not null;

    /// <summary>Default currency in ISO 4217 format (e.g. "EUR", "USD", "GBP").</summary>
    public string Currency { get; set; } = "EUR";

    /// <summary>URL to redirect the user to after completing the first payment (mandate creation).</summary>
    public string FirstPaymentRedirectUrl { get; set; } = "/billing/success";

    /// <summary>Local path for the webhook middleware to match (e.g. "/cashier/webhook").</summary>
    public string WebhookPath { get; set; } = "/cashier/webhook";

    /// <summary>Full URL sent to Mollie for webhook callbacks (e.g. "https://example.com/cashier/webhook"). If empty, WebhookPath is used as fallback.</summary>
    public string WebhookUrl { get; set; } = string.Empty;

    /// <summary>Resolves the webhook URL to send to Mollie. Returns <see cref="WebhookUrl"/> if set, otherwise falls back to <see cref="WebhookPath"/>.</summary>
    public string EffectiveWebhookUrl => string.IsNullOrEmpty(WebhookUrl) ? WebhookPath : WebhookUrl;

    /// <summary>
    /// Number of days for the grace period after cancellation. Default is 30. Applies to
    /// subscriptions without a price (<see cref="Models.Subscription{TKey}.PriceNet"/> null); a
    /// priced subscription ends with its paid cycle instead.
    /// </summary>
    public int GracePeriodDays { get; set; } = 30;

    /// <summary>
    /// The billing cycle of the MollieNative engine. Default <see cref="BillingInterval.Month"/>:
    /// a calendar month, sent to Mollie as <c>"1 month"</c>, charged on the same day each month
    /// (the last day where the month is shorter). <see cref="BillingInterval.Days"/> uses
    /// <see cref="CycleDays"/>, for example to make cycles short in a test run.
    /// </summary>
    public BillingInterval Interval { get; set; } = BillingInterval.Month;

    /// <summary>
    /// Length of one cycle in days when <see cref="Interval"/> is <see cref="BillingInterval.Days"/>,
    /// sent to Mollie as <c>"{CycleDays} days"</c>. Default 30. Ignored for monthly cycles.
    /// </summary>
    public int CycleDays { get; set; } = 30;

    /// <summary>
    /// Tax rate in percent that <see cref="Services.ConfigPlanPriceResolver{TKey}"/> uses for a
    /// plan without its own <c>TaxRatePercent</c>. Default 0. Not read by any other component.
    /// </summary>
    public decimal DefaultTaxRatePercent { get; set; }

    /// <summary>The billing engine to use. MollieNative uses Mollie's built-in recurring; Managed handles billing logic locally.</summary>
    public BillingEngineType BillingEngine { get; set; } = BillingEngineType.MollieNative;

    /// <summary>Interval between managed billing engine processing runs. Only used with <see cref="BillingEngineType.Managed"/>.</summary>
    public TimeSpan ProcessingInterval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Passes in a row that may fail to ask Mollie about an interrupted cycle charge before
    /// <c>ChargeLookupFailed</c> is dispatched (once per item). The item is never charged while the
    /// answer is missing, and later passes keep asking. Default 24: a day at the default
    /// <see cref="ProcessingInterval"/>. Only used with <see cref="BillingEngineType.Managed"/>.
    /// </summary>
    public int ChargeLookupMaxAttempts { get; set; } = 24;

    /// <summary>
    /// Format string for order numbers, <c>{0}</c> being the auto-increment order ID.
    /// </summary>
    /// <remarks>
    /// Read since 0.5.0, when the Managed engine began writing an order header. Before that
    /// nothing built an order number and a value here changed nothing.
    /// <para>
    /// A value that is not a usable format string, or one producing more than the column's 50
    /// characters, leaves the number null and logs it rather than failing the billing run: the
    /// charge has already happened by then, and an order without a number is the smaller problem.
    /// Set it empty to omit order numbers entirely.
    /// </para>
    /// </remarks>
    public string OrderNumberFormat { get; set; } = "ORD-{0:D6}";

    /// <summary>Amount charged for payment method update verification (zero-value mandate check). Default: 0.01 EUR.</summary>
    public decimal PaymentMethodUpdateAmount { get; set; } = 0.01m;

    /// <summary>URL to redirect the user to after updating their payment method.</summary>
    public string PaymentMethodUpdateRedirectUrl { get; set; } = "/billing/payment-method-updated";

    /// <summary>
    /// What happens after a payment fails: reminders, the grace period and the cancellation. Off
    /// by default. Both engines (Managed since 0.6.0-beta.8).
    /// </summary>
    public DunningOptions Dunning { get; set; } = new();

    /// <summary>
    /// How the webhook hands its events to <see cref="Interfaces.ICashierEventDispatcher"/>: through
    /// the <c>cashier_outbox_events</c> table (default), so an event whose handler throws is
    /// dispatched again later. Needs that table; see <see cref="OutboxOptions.Enabled"/>.
    /// </summary>
    public OutboxOptions Outbox { get; set; } = new();
}

/// <summary>
/// The event outbox of the webhook. Each event is stored in <c>cashier_outbox_events</c> and then
/// dispatched; a dispatch that throws is logged and tried again by
/// <see cref="Services.OutboxBackgroundService{TKey}"/>, and the events after it are dispatched
/// anyway. Delivery is at least once: a handler must tolerate seeing an event twice.
/// </summary>
public class OutboxOptions
{
    /// <summary>
    /// On by default. Off, the webhook dispatches as before 0.6.0-beta.10: directly, and an
    /// exception from a handler ends the call (the middleware answers 500) and loses the events
    /// after it. Off needs no <c>cashier_outbox_events</c> table.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often failed events are tried again. Default one minute.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Failed dispatches after which an event is given up (kept in the table, logged as an error).
    /// The wait between attempts doubles from one minute up to one hour, so the default 25 spans
    /// about a day.
    /// </summary>
    public int MaxAttempts { get; set; } = 25;

    /// <summary>
    /// Days a dispatched event is kept before <see cref="Services.OutboxBackgroundService{TKey}"/>
    /// deletes it (checked about once an hour). Default 30; 1 to 36500; null keeps dispatched events.
    /// Events not dispatched (waiting or given up) are never deleted. The same event arriving again
    /// after its row was deleted is dispatched again.
    /// </summary>
    public int? RetentionDays { get; set; } = 30;
}

/// <summary>
/// Dunning on both engines. The library never charges a failed amount again: it dispatches
/// reminders, keeps access for a grace period, and cancels the subscription at the end (at Mollie
/// on MollieNative; locally on Managed, which registers nothing there). On Managed a
/// <c>past_due</c> subscription is not charged for later cycles either until it is settled. The
/// customer settles through <c>PayOutstandingAsync</c>. All days count from
/// <see cref="Models.Subscription{TKey}.PastDueSince"/>.
/// </summary>
public class DunningOptions
{
    /// <summary>
    /// Runs the dunning job (reminders and cancellation). Off by default. The grace period of
    /// <c>HasAccess</c> applies either way.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>Days a <c>past_due</c> subscription keeps access. Default 7.</summary>
    public int GraceDays { get; set; } = 7;

    /// <summary>
    /// Days on which a <see cref="Events.DunningReminderDue{TKey}"/> is dispatched, ascending.
    /// Day 0 is <see cref="Events.SubscriptionPastDue{TKey}"/>. Default 3 and 7.
    /// </summary>
    public IList<int> ReminderDays { get; set; } = [3, 7];

    /// <summary>
    /// Day on which the subscription is cancelled (at Mollie on MollieNative, locally on Managed;
    /// the debt stays payable) and
    /// <see cref="Events.SubscriptionCancelledForNonPayment{TKey}"/> is dispatched. Default 14.
    /// </summary>
    public int CancelAfterDays { get; set; } = 14;

    /// <summary>How often the dunning job runs. Default one hour.</summary>
    public TimeSpan CheckInterval { get; set; } = TimeSpan.FromHours(1);
}

/// <summary>
/// Determines which billing engine is used for subscription management.
/// </summary>
public enum BillingEngineType
{
    /// <summary>Use Mollie's built-in recurring payments API. Mollie manages the billing cycle.</summary>
    MollieNative,

    /// <summary>Manage billing cycles locally. The library creates on-demand payments via Mollie.</summary>
    Managed
}

/// <summary>How the MollieNative engine measures a billing cycle.</summary>
public enum BillingInterval
{
    /// <summary>A calendar month, anchored on the day Mollie charges.</summary>
    Month,

    /// <summary><see cref="CashierMollieOptions.CycleDays"/> days.</summary>
    Days,
}
