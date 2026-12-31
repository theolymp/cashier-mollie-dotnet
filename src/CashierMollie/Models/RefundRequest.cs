using System.ComponentModel.DataAnnotations;

namespace CashierMollie.Models;

/// <summary>
/// A refund the library means to make. Stored, with its booking on the payment, before Mollie is
/// asked, so a crash at any point leaves something to resume. Open while
/// <see cref="MollieRefundId"/> is null. Mapped to the "cashier_refund_requests" table.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public class RefundRequest<TKey> : IHasTimestamps, IHasConcurrencyToken where TKey : IEquatable<TKey>
{
    /// <summary>Auto-increment primary key.</summary>
    [Key]
    public long Id { get; set; }

    /// <summary>Foreign key to the billable owner.</summary>
    [Required]
    public TKey OwnerId { get; set; } = default!;

    /// <summary>The local payment being refunded.</summary>
    public long PaymentId { get; set; }

    /// <summary>The caller's name for this refund.</summary>
    [Required]
    [MaxLength(255)]
    public string IdempotencyKey { get; set; } = "";

    /// <summary>Hex SHA-256 of the key; unique together with <see cref="PaymentId"/>.</summary>
    [Required]
    [MaxLength(64)]
    public string KeyHash { get; set; } = "";

    /// <summary>Sent to Mollie as refund metadata and Idempotency-Key.</summary>
    [Required]
    [MaxLength(32)]
    public string Reference { get; set; } = "";

    /// <summary>Gross amount.</summary>
    public decimal Amount { get; set; }

    /// <summary>ISO 4217 currency code.</summary>
    [Required]
    [MaxLength(3)]
    public string Currency { get; set; } = "EUR";

    /// <summary>Description sent to Mollie.</summary>
    [MaxLength(500)]
    public string? Description { get; set; }

    /// <summary>The Mollie refund, once it is known; null while the request is open.</summary>
    [MaxLength(255)]
    public string? MollieRefundId { get; set; }

    /// <summary>When Mollie was last asked; null if it never was.</summary>
    public DateTimeOffset? SentAt { get; set; }

    /// <summary>When <c>RefundUnresolved</c> was raised for this request.</summary>
    public DateTimeOffset? ReportedAt { get; set; }

    /// <summary>
    /// When a person gave the request up (<c>DiscardPendingAsync</c>). Its booking is released and
    /// the row stays, so that the same key never pays later.
    /// </summary>
    public DateTimeOffset? DiscardedAt { get; set; }

    /// <summary>When this record was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>When this record was last updated.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Concurrency token.</summary>
    public uint RowVersion { get; set; }
}
