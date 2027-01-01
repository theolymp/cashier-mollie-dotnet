using CashierMollie.Models;

namespace CashierMollie.Interfaces;

/// <summary>
/// Optional. Register one to suspend the cancellation for non-payment of a single subscription,
/// for example while a person checks a disputed debt. The dunning job asks it on the cancel day,
/// for each subscription, before any call to Mollie.
/// </summary>
/// <remarks>
/// <para>
/// The answer is a lease, so that setting a hold cannot slip in between the question and the
/// cancellation. To make "the hold is set" true, take one lock per subscription that works across
/// all your processes (a database lock, not <c>SemaphoreSlim</c> when you run several instances):
/// </para>
/// <list type="number">
/// <item><description><see cref="TryAcquireAsync"/> takes the lock, then reads your hold. Held: free
/// the lock and return <see langword="null"/>. Not held: return a lease whose
/// <see cref="IAsyncDisposable.DisposeAsync"/> frees the lock. Free it too before you
/// throw.</description></item>
/// <item><description>The code that sets a hold takes the same lock, then reads the subscription
/// again. <see cref="Subscription{TKey}.EndsAt"/> set means it is already cancelled: report that
/// instead of success. Otherwise store the hold and free the lock.</description></item>
/// </list>
/// <para>
/// The library disposes the lease right after it saved <see cref="Subscription{TKey}.EndsAt"/>,
/// before it dispatches events, and also when the cancellation fails or is aborted. Do not put the
/// lock in a transaction of the <c>CashierDbContext</c> the job uses: freeing it would roll back
/// that save. Nor call <c>DunningService.ProcessAsync</c> inside a transaction of your own: the
/// lease would be freed before <c>EndsAt</c> is committed. The lease is held across the calls to
/// Mollie, so a database lock keeps its connection busy for that long.
/// </para>
/// <para>
/// Still open with a lock: if a cancellation reached Mollie but was not recorded (the process died,
/// the save failed, the answer was lost), <c>EndsAt</c> is empty although Mollie no longer charges,
/// and a hold set afterwards does not undo that. The error is logged, except when the process died.
/// Without a lock, a hold set while a cancellation is running is reported as set and the
/// subscription is cancelled all the same.
/// </para>
/// <para>
/// It only holds the cancellation: reminder events, <c>past_due</c>, <c>HasAccess</c> and the debt
/// are unaffected, and cancellations a consumer or Mollie makes are not asked about. While held,
/// nothing is stored and no event is dispatched; the next pass asks again. Do not change the
/// subscription here.
/// </para>
/// </remarks>
public interface IDunningHold<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>
    /// Null to leave the subscription uncancelled for now; otherwise a lease under which it is
    /// cancelled. An exception also leaves it uncancelled: it is logged and the pass goes on with
    /// the other subscriptions. A call that never returns stops the pass, so bound your wait.
    /// </summary>
    ValueTask<IAsyncDisposable?> TryAcquireAsync(Subscription<TKey> subscription, CancellationToken ct = default);
}
