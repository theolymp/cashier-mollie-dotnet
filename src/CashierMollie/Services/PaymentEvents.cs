using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.Extensions.Logging;

namespace CashierMollie.Services;

/// <summary>
/// The payment event for a status the library stores first. The webhook dispatches
/// <see cref="OrderPaymentPaid{TKey}"/> and <see cref="OrderPaymentFailed{TKey}"/> only when the
/// status changes, so a mandate charge that Mollie answers with its final status (a card paid or
/// declined at once) would get none: the code that stores that status dispatches it instead.
/// </summary>
internal static partial class PaymentEvents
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

    /// <summary>As <see cref="DispatchIfFinalAsync{TKey}"/>, recorded in an outbox with the webhook's keys.</summary>
    internal static Task RecordIfFinalAsync<TKey>(OutboxService<TKey> outbox, Payment<TKey> payment,
        Subscription<TKey>? subscription, CancellationToken ct) where TKey : IEquatable<TKey>
    {
        if (payment.Status == "paid")
        {
            return outbox.RecordAsync(new OrderPaymentPaid<TKey>(payment, subscription, payment.OwnerId),
                $"OrderPaymentPaid:{payment.Id}", ct);
        }

        if (NativeSubscriptions.IsFailedStatus(payment.Status))
        {
            return outbox.RecordAsync(new OrderPaymentFailed<TKey>(payment, subscription, payment.OwnerId),
                $"OrderPaymentFailed:{payment.Id}:{payment.Status}", ct);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Dispatches what <paramref name="outbox"/> recorded after a charge. Never throws (except on
    /// cancellation): the charge is saved, and a caller seeing an exception would charge again. A
    /// handler's exception is retried by the outbox; with the outbox off it is only logged.
    /// </summary>
    internal static async Task DispatchAfterChargeAsync<TKey>(OutboxService<TKey> outbox, ILogger logger,
        string charge, CancellationToken ct) where TKey : IEquatable<TKey>
    {
        try
        {
            await outbox.DispatchRecordedAsync(ct, afterCharge: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogEventsAfterChargeFailed(logger, charge, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Charge {Charge} is recorded, but dispatching its events failed")]
    private static partial void LogEventsAfterChargeFailed(ILogger logger, string charge, Exception ex);
}
