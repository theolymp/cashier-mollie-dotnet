using System.ComponentModel.DataAnnotations;

namespace CashierMollie.Models;

/// <summary>
/// An event the webhook recorded before handing it to <see cref="Interfaces.ICashierEventDispatcher"/>.
/// Mapped to the "cashier_outbox_events" table. A row stays until its dispatch went through, so a
/// handler that throws gets the event again later (<see cref="Services.OutboxService{TKey}"/>)
/// instead of losing it and every event after it. Dispatched rows are deleted after
/// <see cref="OutboxOptions.RetentionDays"/>.
/// </summary>
public class OutboxEvent : IHasTimestamps, IHasConcurrencyToken
{
    /// <summary>Auto-increment primary key; also the delivery order.</summary>
    [Key]
    public long Id { get; set; }

    /// <summary>
    /// Full name of the event type in <c>CashierMollie.Events</c>, generic definition for a
    /// generic event (e.g. <c>CashierMollie.Events.OrderPaymentPaid`1</c>).
    /// </summary>
    [Required]
    [MaxLength(255)]
    public string EventType { get; set; } = default!;

    /// <summary>The event as JSON, without navigation properties.</summary>
    [Required]
    public string Payload { get; set; } = default!;

    /// <summary>
    /// What makes this event unique, e.g. <c>OrderPaymentPaid:42:paid</c>. Unique in the table: the
    /// same event recorded a second time is not recorded and not dispatched again, as long as its
    /// row exists (see <see cref="OutboxOptions.RetentionDays"/>).
    /// </summary>
    [Required]
    [MaxLength(200)]
    public string DedupKey { get; set; } = default!;

    /// <summary>How many dispatches of this event failed.</summary>
    public int Attempts { get; set; }

    /// <summary>The last failure, shortened; null while none failed.</summary>
    [MaxLength(2000)]
    public string? LastError { get; set; }

    /// <summary>
    /// No instance picks the row up before this time: it is being dispatched, or waits for its
    /// next attempt. Null when it is due.
    /// </summary>
    public DateTimeOffset? LockedUntil { get; set; }

    /// <summary>When the dispatch went through; null while it has not.</summary>
    public DateTimeOffset? DispatchedAt { get; set; }

    /// <summary>Optimistic concurrency token, incremented on each update.</summary>
    [ConcurrencyCheck]
    public uint RowVersion { get; set; }

    /// <summary>When this record was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this record was last updated.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
