using Microsoft.Extensions.Logging;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;

namespace CashierMollie.Services;

/// <summary>What the charge builder and the webhook do alike for a one-off charge.</summary>
internal static partial class ChargeRecords
{
    /// <summary>Metadata key every one-off charge carries at Mollie; reserved.</summary>
    public const string MetadataKey = "cashier_charge";

    /// <summary>
    /// Records <paramref name="molliePaymentId"/> for <paramref name="charge"/> in two saves. The
    /// first adds the payment (as <c>open</c>) and the order. The second sets the charge's payment
    /// id, the status and the events together: a charge with a payment id has its events stored, and
    /// one without is completed by a repeat or the webhook, wherever a crash hit. Saved without the
    /// caller's cancellation: the customer is charged by now. The caller dispatches the returned
    /// outbox.
    /// </summary>
    /// <param name="db">The context.</param>
    /// <param name="charge">The stored charge.</param>
    /// <param name="molliePaymentId">The payment Mollie made for it.</param>
    /// <param name="status">Its status; <c>open</c> leaves the status and its events to the caller.</param>
    /// <param name="now">Stamped as <c>PaidAt</c> or <c>FailedAt</c> with a final status.</param>
    /// <param name="logger">Where a second payment for the charge is reported.</param>
    /// <param name="newOutbox">The outbox the events are recorded in.</param>
    /// <param name="attempts">How often to read again after another writer got in between.</param>
    public static async Task<(Payment<TKey> Payment, Order<TKey> Order, OutboxService<TKey> Outbox)> RecordAsync<TKey>(
        CashierDbContext<TKey> db, Charge<TKey> charge, string molliePaymentId, string status,
        DateTimeOffset now, Func<OutboxService<TKey>> newOutbox, ILogger logger, int attempts = 3)
        where TKey : IEquatable<TKey>
    {
        for (var attempt = 1; ; attempt++)
        {
            var outbox = newOutbox();
            var payment = await db.Payments.FirstOrDefaultAsync(p => p.MolliePaymentId == molliePaymentId);
            var order = await db.Orders.FirstOrDefaultAsync(o => o.MolliePaymentId == molliePaymentId);
            try
            {
                if (payment is null)
                {
                    db.Payments.Add(payment = new Payment<TKey>
                    {
                        OwnerId = charge.OwnerId,
                        MolliePaymentId = molliePaymentId,
                        Status = "open",
                        Amount = charge.Amount,
                        Currency = charge.Currency,
                        MollieMandateId = charge.MollieMandateId,
                        CreatedAt = now,
                    });
                }

                if (order is null)
                {
                    db.Orders.Add(order = new Order<TKey>
                    {
                        OwnerId = charge.OwnerId,
                        Currency = charge.Currency,
                        Subtotal = charge.Amount,
                        Total = charge.Amount,
                        TotalDue = charge.Amount,
                        MolliePaymentId = molliePaymentId,
                    });
                }

                await db.SaveChangesAsync(CancellationToken.None);
                if (charge.MolliePaymentId == molliePaymentId)
                    return (payment, order, outbox);

                if (charge.MolliePaymentId is null)
                {
                    charge.MolliePaymentId = molliePaymentId;
                    charge.UnresolvedSince = null;
                }
                else
                {
                    // Keep the first: both payments are on record, and someone has to look.
                    LogSecondPayment(logger, charge.Reference, charge.MolliePaymentId, molliePaymentId);
                    await outbox.RecordAsync(
                        Unresolved(charge, $"Payment {molliePaymentId} is a second payment for this charge."),
                        $"ChargeMismatch:{molliePaymentId}", CancellationToken.None, withStateSave: true);
                }

                await outbox.RecordAsync(new OrderCreated<TKey>(order.Id, charge.OwnerId),
                    $"OrderCreated:{order.Id}", CancellationToken.None, withStateSave: true);
                if (payment.Status == "open" && status != "open")
                {
                    payment.Status = status;
                    if (status == "paid")
                        payment.PaidAt = now;
                    else if (NativeSubscriptions.IsFailedStatus(status))
                        payment.FailedAt = now;
                    await PaymentEvents.RecordIfFinalAsync(outbox, payment, null, CancellationToken.None);
                }

                await db.SaveChangesAsync(CancellationToken.None);
                return (payment, order, outbox);
            }
            catch (DbUpdateException) when (attempt < attempts)
            {
                // The webhook or a repeat wrote in between: drop ours and read theirs.
                foreach (var entry in db.ChangeTracker.Entries<OutboxEvent>()
                             .Where(e => e.State == EntityState.Added).ToList())
                {
                    entry.State = EntityState.Detached;
                }

                if (payment is not null)
                    db.Entry(payment).State = EntityState.Detached;
                if (order is not null)
                    db.Entry(order).State = EntityState.Detached;
                await db.Entry(charge).ReloadAsync(CancellationToken.None);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "One-off charge {Reference} has two payments, {First} and {Second}: the customer may have paid twice. "
            + "Check both in the Mollie dashboard and refund one if both are paid")]
    private static partial void LogSecondPayment(ILogger logger, string reference, string first, string second);

    public static ChargeUnresolved<TKey> Unresolved<TKey>(Charge<TKey> charge, string reason)
        where TKey : IEquatable<TKey> =>
        new(charge.Id, charge.IdempotencyKey, charge.MollieCustomerId, charge.Reference, charge.Amount,
            charge.Currency, reason, charge.OwnerId);
}
