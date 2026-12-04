using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;

namespace CashierMollie.Services;

/// <summary>
/// The payment event for a status the library stores first. The webhook dispatches
/// <see cref="OrderPaymentPaid{TKey}"/> and <see cref="OrderPaymentFailed{TKey}"/> only when the
/// status changes, so a mandate charge that Mollie answers with its final status (a card paid or
/// declined at once) would get none: the code that stores that status dispatches it instead.
/// </summary>
internal static class PaymentEvents
{
    internal static Task DispatchIfFinalAsync<TKey>(ICashierEventDispatcher dispatcher, Payment<TKey> payment,
        Subscription<TKey>? subscription, CancellationToken ct) where TKey : IEquatable<TKey>
    {
        if (payment.Status == "paid")
            return dispatcher.DispatchAsync(new OrderPaymentPaid<TKey>(payment, subscription, payment.OwnerId), ct);
        if (NativeSubscriptions.IsFailedStatus(payment.Status))
            return dispatcher.DispatchAsync(new OrderPaymentFailed<TKey>(payment, subscription, payment.OwnerId), ct);
        return Task.CompletedTask;
    }
}
