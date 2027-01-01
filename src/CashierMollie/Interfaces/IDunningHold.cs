using CashierMollie.Models;

namespace CashierMollie.Interfaces;

/// <summary>
/// Optional. Register one to suspend the cancellation for non-payment of a single subscription,
/// for example while a person checks a disputed debt. The dunning job asks it on the cancel day,
/// for each subscription, right before it would cancel and before any call to Mollie.
/// </summary>
/// <remarks>
/// It only holds the cancellation: reminder events, <c>past_due</c>, <c>HasAccess</c> and the debt
/// are unaffected, and cancellations a consumer or Mollie makes are not asked about. While held,
/// nothing is stored and no event is dispatched; the next pass asks again. Once it answers
/// <see langword="false"/> the subscription is cancelled on that pass. The dunning job is not the
/// only reader of the subscription: do not change it here.
/// </remarks>
public interface IDunningHold<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>
    /// True to leave the subscription uncancelled for now. An exception also leaves it uncancelled:
    /// it is logged and the pass goes on with the other subscriptions.
    /// </summary>
    ValueTask<bool> IsHeldAsync(Subscription<TKey> subscription, CancellationToken ct = default);
}
