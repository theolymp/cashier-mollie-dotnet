using System.ComponentModel.DataAnnotations;

namespace CashierMollie.Models;

/// <summary>
/// One intended one-off charge, stored before Mollie is called, so that a repeat with the same key
/// never charges a second time, however much later it comes and whatever crashed in between.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public class Charge<TKey> : IHasTimestamps, IHasConcurrencyToken where TKey : IEquatable<TKey>
{
    /// <summary>Primary key.</summary>
    [Key]
    public long Id { get; set; }

    /// <summary>The billable owner.</summary>
    [Required]
    public TKey OwnerId { get; set; } = default!;

    /// <summary>The caller's key, as given.</summary>
    [Required]
    [MaxLength(255)]
    public string IdempotencyKey { get; set; } = "";

    /// <summary>SHA-256 of the key; unique per owner. A hash, so that no collation equates two keys.</summary>
    [Required]
    [MaxLength(64)]
    public string KeyHash { get; set; } = "";

    /// <summary>SHA-256 of amount, currency, description and metadata.</summary>
    [Required]
    [MaxLength(64)]
    public string Fingerprint { get; set; } = "";

    /// <summary>Sent to Mollie in the payment's metadata; finds the payment again.</summary>
    [Required]
    [MaxLength(32)]
    public string Reference { get; set; } = "";

    /// <summary>The Mollie customer charged.</summary>
    [Required]
    [MaxLength(255)]
    public string MollieCustomerId { get; set; } = "";

    /// <summary>The mandate charged; null for a first payment through the checkout.</summary>
    [MaxLength(255)]
    public string? MollieMandateId { get; set; }

    /// <summary>The amount.</summary>
    public decimal Amount { get; set; }

    /// <summary>ISO 4217 currency code.</summary>
    [Required]
    [MaxLength(3)]
    public string Currency { get; set; } = "EUR";

    /// <summary>The Mollie payment; null while the outcome is not recorded.</summary>
    [MaxLength(255)]
    public string? MolliePaymentId { get; set; }

    /// <summary>When the payment request was last sent.</summary>
    public DateTimeOffset AttemptedAt { get; set; }

    /// <summary>Set while Mollie could not be asked what became of the request.</summary>
    public DateTimeOffset? UnresolvedSince { get; set; }

    /// <inheritdoc />
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <inheritdoc />
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <inheritdoc />
    public uint RowVersion { get; set; }
}
