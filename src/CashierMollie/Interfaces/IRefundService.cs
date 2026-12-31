using CashierMollie.Models;

namespace CashierMollie.Interfaces;

/// <summary>Service for creating and managing refunds.</summary>
/// <remarks>The library's engine stores the request of an early end or upgrade itself, then calls
/// <see cref="RefundAsync"/> with its key; a replacement of this service has to send that stored row.</remarks>
public interface IRefundService<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>
    /// Creates a refund for a payment. Defaults to full amount if amount is null.
    /// <paramref name="idempotencyKey"/> names this intended refund: repeating it returns the same
    /// refund, or finishes it after a crash, and never refunds twice. Use a new key for a new refund.
    /// </summary>
    /// <exception cref="Exceptions.RefundPendingException">It is not known whether Mollie made the
    /// refund, or it is not sent yet. It stays booked; repeat later with the same key.</exception>
    /// <exception cref="Exceptions.RefundConflictException">The key was used on this payment for
    /// another amount or description.</exception>
    Task<Refund<TKey>> RefundAsync(Payment<TKey> payment, string idempotencyKey, decimal? amount = null,
        string? description = null, CancellationToken ct = default);

    /// <summary>Refunds the complete payment amount. See <see cref="RefundAsync"/>.</summary>
    Task<Refund<TKey>> RefundCompletelyAsync(Payment<TKey> payment, string idempotencyKey,
        CancellationToken ct = default);

    /// <summary>
    /// Finishes refunds a crash or a lost answer left open. Called by the recovery job. Returns how
    /// many it completed.
    /// </summary>
    Task<int> ResumePendingAsync(CancellationToken ct = default);

    /// <summary>
    /// Gives up a refund that was reported with <c>RefundUnresolved</c>: its booking is released and
    /// the key is used up. Call it only after checking in the Mollie dashboard that the refund was
    /// not made. A request held up somewhere can still reach Mollie afterwards, so this is never
    /// done automatically. Returns the refund, and discards nothing, if Mollie lists it; else null.
    /// <b>Warning:</b> a new refund with a new key after discarding pays twice if the discarded
    /// request still arrives at Mollie, for example from a process that was suspended while sending.
    /// Stop or restart such processes first.
    /// </summary>
    Task<Refund<TKey>?> DiscardPendingAsync(Payment<TKey> payment, string idempotencyKey,
        CancellationToken ct = default);

    /// <summary>Gets a refund by its local ID.</summary>
    Task<Refund<TKey>?> GetRefundAsync(long refundId, CancellationToken ct = default);

    /// <summary>Gets all refunds for a payment.</summary>
    Task<List<Refund<TKey>>> GetRefundsForPaymentAsync(long paymentId, CancellationToken ct = default);
}
