using System.Globalization;
using CashierMollie.Data;
using CashierMollie.Events;
using CashierMollie.Interfaces;
using CashierMollie.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Mollie.Api.Models.Payment.Response;

namespace CashierMollie.Services;

/// <summary>
/// Processes Mollie's payment webhooks: status, activation, chargebacks, and since 0.6.0 the
/// payments Mollie creates on its own for a registered subscription.
/// </summary>
/// <typeparam name="TKey">The type of the owner's primary key.</typeparam>
public partial class WebhookService<TKey> : IWebhookService where TKey : IEquatable<TKey>
{
    private readonly CashierDbContext<TKey> _db;
    private readonly IMollieClientService _mollieClient;
    private readonly ICashierEventDispatcher _eventDispatcher;
    private readonly CashierMollieOptions _options;
    private readonly ILogger<WebhookService<TKey>> _logger;
    private readonly TimeProvider _time = TimeProvider.System;
    private OutboxService<TKey>? _outbox;

    // Created on first use: the clock is set after the first constructor has run.
    private OutboxService<TKey> Outbox =>
        _outbox ??= new OutboxService<TKey>(_db, _eventDispatcher, _options.Outbox, _logger, _time);

    /// <summary>Initializes a new instance of <see cref="WebhookService{TKey}"/>.</summary>
    public WebhookService(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ILogger<WebhookService<TKey>> logger)
    {
        _db = db;
        _mollieClient = mollieClient;
        _eventDispatcher = eventDispatcher;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>
    /// As the constructor without it, with the clock of the subscription lifecycle and the
    /// dunning schedule: billing cycles, trials, grace periods, cancellations and <c>HasAccess</c>.
    /// </summary>
    public WebhookService(
        CashierDbContext<TKey> db,
        IMollieClientService mollieClient,
        ICashierEventDispatcher eventDispatcher,
        IOptions<CashierMollieOptions> options,
        ILogger<WebhookService<TKey>> logger,
        TimeProvider time)
        : this(db, mollieClient, eventDispatcher, options, logger)
    {
        ArgumentNullException.ThrowIfNull(time);
        _time = time;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Mollie charged {Charged} for subscription {SubscriptionId}, but its price is {Expected} "
            + "gross. The payment is recorded at the stored net and tax rate; check the amount at Mollie.")]
    private partial void LogCycleAmountMismatch(long subscriptionId, decimal charged, decimal expected);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Mollie charged ended subscription {SubscriptionId} with payment {PaymentId}; cancelling "
            + "it at Mollie again. The payment is recorded and may need a refund.")]
    private partial void LogChargedAfterEnd(long subscriptionId, string paymentId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Subscription {SubscriptionId}: the outstanding amount was paid, but the Mollie "
            + "subscription could not be moved to the new mandate; its next charge may fail again.")]
    private partial void LogMandateSwitchFailed(long subscriptionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Could not cancel ended subscription {SubscriptionId} at Mollie again.")]
    private partial void LogCancelAgainFailed(long subscriptionId, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug,
        Message = "Webhook for payment {PaymentId}, which Mollie does not know (404); ignored.")]
    private partial void LogUnknownPayment(string paymentId);

    /// <inheritdoc />
    /// <remarks>
    /// Events are recorded in the outbox (<see cref="OutboxOptions"/>) while the payment is
    /// processed and dispatched at the end. A handler that throws does not end the call: its event
    /// is tried again later, and the events after it are dispatched. When processing throws, the
    /// events recorded so far whose state was saved are stored and dispatched later.
    /// </remarks>
    public async Task HandlePaymentAsync(string molliePaymentId, CancellationToken ct = default)
    {
        try
        {
            await ProcessPaymentAsync(molliePaymentId, ct);
        }
        catch
        {
            await Outbox.SaveAfterFailureAsync();
            throw;
        }

        await Outbox.DispatchRecordedAsync(ct);
    }

    private async Task ProcessPaymentAsync(string molliePaymentId, CancellationToken ct)
    {
        // Fetch payment details from Mollie. The webhook is reachable by anyone, so an id Mollie
        // does not know is someone else's guess, not a failure: nothing to do, and nothing for
        // Mollie to retry. Every other error (401, 5xx, timeout) still throws, so Mollie retries.
        PaymentResponse molliePayment;
        try
        {
            molliePayment = await _mollieClient.GetPaymentAsync(molliePaymentId, ct);
        }
        catch (Exception ex) when (IsNotFound(ex))
        {
            LogUnknownPayment(molliePaymentId);
            return;
        }

        // Find local payment record
        var localPayment = await _db.Payments
            .FirstOrDefaultAsync(p => p.MolliePaymentId == molliePaymentId, ct);

        // A payment Mollie created by itself for a registered subscription is unknown locally
        // until its first webhook. Before 0.6.0 every such payment was ignored here; no library
        // path registered a subscription at Mollie, so none ever arrived.
        bool isCyclePayment = false;
        if (localPayment == null && !string.IsNullOrEmpty(molliePayment.SubscriptionId))
        {
            localPayment = await RecordCyclePaymentAsync(molliePayment, ct);
            isCyclePayment = localPayment != null;
        }
        else if (localPayment != null && !string.IsNullOrEmpty(molliePayment.SubscriptionId))
        {
            isCyclePayment = true;
        }

        else if (localPayment == null || localPayment.SubscriptionId == null)
        {
            // A one-off charge whose record was never saved: the process stopped after the call.
            localPayment = await RecordChargePaymentAsync(molliePayment, ct) ?? localPayment;
        }

        if (localPayment == null)
            return; // Unknown payment, ignore

        // A refund of ours that failed since releases its booking, here or at the same time in the
        // background job. Mollie is read again after the local payment, so that the comparison below
        // does not set an answer from before a release against a payment from after it.
        if (await _db.RefundRequests.AnyAsync(r => r.PaymentId == localPayment.Id, ct))
        {
            await RefundRequests.SyncStatusesAsync(_db, _mollieClient, Outbox, _logger, localPayment.Id, ct);
            await _db.Entry(localPayment).ReloadAsync(ct);
            molliePayment = await _mollieClient.GetPaymentAsync(molliePaymentId, ct);
        }

        // Parse chargeback amount once (reused in idempotency check and processing)
        decimal? mollieChargebackAmount = molliePayment.AmountChargedBack != null
            ? molliePayment.AmountChargedBack.Value
            : null;

        // Money refunded at Mollie. Our own refunds are booked before Mollie is asked for them
        // (RefundService), so anything above the stored amount was refunded somewhere else.
        decimal? mollieRefundedAmount = molliePayment.AmountRefunded?.Value;

        // Check if there's anything new to process
        bool statusChanged = localPayment.Status != molliePayment.Status;
        bool hasNewChargeback = mollieChargebackAmount > localPayment.AmountChargedBack;

        // With a refund request of ours open, a smaller total can still hold a refund made elsewhere.
        bool hasNewRefund = mollieRefundedAmount > localPayment.AmountRefunded
            || (mollieRefundedAmount > 0m && await HasOpenRefundAsync(localPayment.Id, ct));

        if (!statusChanged && !hasNewChargeback && !hasNewRefund)
        {
            // A repeat of a paid webhook still finishes a registration that failed the first
            // time: Mollie retries the webhook when we answer with an error, and the status was
            // already saved by then.
            if (molliePayment.Status == "paid")
                await EnsureRegisteredAtMollieAsync(localPayment, ct);

            // The same goes for the payment-default state: it is derived from what is stored, so a
            // retry after a failure between the two saves still locks or unlocks correctly.
            if (localPayment.SubscriptionId.HasValue
                && await _db.Subscriptions.FindAsync([localPayment.SubscriptionId.Value], ct) is { } retried)
            {
                await ReconcileDefaultAsync(retried, localPayment, ct);
            }

            return;
        }

        // Update local record
        localPayment.Status = molliePayment.Status ?? localPayment.Status;
        localPayment.MollieMandateId = molliePayment.MandateId ?? localPayment.MollieMandateId;

        // Only on a change: a refund or chargeback on a paid payment leaves it "paid".
        if (statusChanged && molliePayment.Status == "paid")
        {
            localPayment.PaidAt = _time.GetUtcNow();
        }
        else if (NativeSubscriptions.IsFailedStatus(molliePayment.Status))
        {
            localPayment.FailedAt = _time.GetUtcNow();
            // A SEPA debit can be reported paid and fail days later. It brought in no money, so it
            // must not keep counting as paid anywhere.
            localPayment.PaidAt = null;
        }

        // The order header of this payment follows it: a one-off charge's order was written when the
        // payment was still open.
        if (statusChanged && await _db.Orders.FirstOrDefaultAsync(o => o.MolliePaymentId == molliePaymentId, ct) is { } order)
        {
            order.MolliePaymentStatus = localPayment.Status;
            if (molliePayment.Status == "paid")
                order.ProcessedAt ??= _time.GetUtcNow();
        }

        // Load related subscription if exists
        Subscription<TKey>? subscription = null;
        if (localPayment.SubscriptionId.HasValue)
            subscription = await _db.Subscriptions.FindAsync([localPayment.SubscriptionId.Value], ct);

        // Capture whether the subscription was pending before we potentially activate it
        bool wasPending = subscription?.Status == SubscriptionStatus.Pending;
        bool activated = false;

        // Activate pending subscription on successful first payment
        if (molliePayment.Status == "paid" && subscription != null
            && subscription.Status == SubscriptionStatus.Pending)
        {
            subscription.Status = SubscriptionStatus.Active;
            bool onTrial = subscription.TrialEndsAt > _time.GetUtcNow();
            if (!onTrial)
            {
                subscription.CycleStartedAt = _time.GetUtcNow();
                subscription.CycleValueNet = localPayment.AmountNet;
            }

            activated = true;
        }
        else if (molliePayment.Status == "paid" && subscription != null && isCyclePayment && statusChanged)
        {
            // A new cycle Mollie charged on its own. The cycle starts on the day it was due
            // (Mollie creates the charge on its date), not on the day a late SEPA debit arrived.
            // Only a due date after the previous cycle start and not in the future is believed.
            DateTimeOffset now = _time.GetUtcNow();
            DateTimeOffset? due = DueDate(molliePayment.CreatedAt);
            // A late report of an older cycle says nothing about the running one.
            if (!(due?.UtcDateTime.Date < subscription.CycleStartedAt?.UtcDateTime.Date))
            {
                subscription.CycleStartedAt = due is { } day && day <= now
                    && (subscription.CycleStartedAt is not { } previous || day > previous)
                    ? day
                    : now;
                subscription.CycleValueNet = localPayment.AmountNet;
            }

            // A downgrade sent earlier takes effect at the first charge at the new price. A charge
            // still at the old amount can arrive after the swap (a slow SEPA debit) and changes
            // nothing.
            if (subscription.NextPlan != null
                && (!subscription.PriceNet.HasValue
                    || localPayment.Amount == NativeSubscriptions.GrossPerCycle(subscription)))
            {
                subscription.Plan = subscription.NextPlan;
                subscription.NextPlan = null;
            }
        }

        // A first payment that fails while the subscription is still pending is not a debt: the
        // subscription never started. Its net is cleared so it is never counted as outstanding,
        // and the subscription ends here. These Mollie statuses are final, so nothing else would
        // ever end it, and a consumer that refuses a second checkout while one is pending would
        // refuse this plan for good.
        if (subscription?.Status == SubscriptionStatus.Pending && NativeSubscriptions.IsFailedStatus(molliePayment.Status))
        {
            localPayment.AmountNet = null;
            localPayment.TaxRatePercent = null;
            subscription.Status = SubscriptionStatus.Cancelled;
            subscription.EndsAt = _time.GetUtcNow();
        }

        // Cancelled while its checkout was open, and paid all the same: nothing starts.
        bool paidAfterCancellation = statusChanged && molliePayment.Status == "paid" && !isCyclePayment
            && subscription is { Status: SubscriptionStatus.Cancelled, CycleStartedAt: null }
            && localPayment.SettlesPaymentId == null
            && !await _db.Payments.AnyAsync(p => p.SubscriptionId == subscription.Id && p.Id != localPayment.Id
                && p.Status == "paid", ct);

        // The events of this status change are stored in the same save as the change. A repeat of
        // the webhook sees the stored status as nothing new and records nothing, so an event stored
        // in a later save was lost when the process stopped between the two. Only for a status
        // that changed: a chargeback on a paid payment leaves Mollie's status "paid", and is not a
        // second payment.
        if (activated)
        {
            await Outbox.RecordAsync(new SubscriptionCreated<TKey>(subscription!, localPayment.OwnerId),
                $"SubscriptionCreated:{subscription!.Id}", ct, withStateSave: true);
        }

        if (statusChanged && molliePayment.Status == "paid")
        {
            await Outbox.RecordAsync(new OrderPaymentPaid<TKey>(localPayment, subscription, localPayment.OwnerId),
                $"OrderPaymentPaid:{localPayment.Id}", ct, withStateSave: true);
        }
        else if (statusChanged && molliePayment.Status is "failed" or "canceled" or "expired")
        {
            await Outbox.RecordAsync(new OrderPaymentFailed<TKey>(localPayment, subscription, localPayment.OwnerId),
                $"OrderPaymentFailed:{localPayment.Id}:{molliePayment.Status}", ct, withStateSave: true);
        }

        if (paidAfterCancellation)
        {
            await Outbox.RecordAsync(new FirstPaymentPaidAfterCancellation<TKey>(localPayment, subscription!, localPayment.OwnerId),
                $"FirstPaymentPaidAfterCancellation:{localPayment.Id}", ct, withStateSave: true);
        }

        if (subscription != null && wasPending)
        {
            if (molliePayment.Status == "paid")
            {
                await Outbox.RecordAsync(new FirstPaymentPaid<TKey>(localPayment, localPayment.OwnerId),
                    $"FirstPaymentPaid:{localPayment.Id}", ct, withStateSave: true);
            }
            else if (molliePayment.Status is "failed" or "canceled" or "expired")
            {
                await Outbox.RecordAsync(new FirstPaymentFailed<TKey>(localPayment, localPayment.OwnerId),
                    $"FirstPaymentFailed:{localPayment.Id}", ct, withStateSave: true);
            }
        }

        await _db.SaveChangesAsync(ct);

        // After the save: the subscription is active once saved, and a failed registration is
        // completed by Mollie's retry, which raises no event.
        if (molliePayment.Status == "paid" && subscription != null && (activated || !isCyclePayment))
        {
            // Also a first cycle charged from a mandate (create or upgrade): the subscription is
            // already active, and this completes its registration at Mollie if that failed at the time.
            await EnsureRegisteredAtMollieAsync(localPayment, ct);
        }

        if (subscription != null)
            await ReconcileDefaultAsync(subscription, localPayment, ct);

        // Check for chargebacks
        if (mollieChargebackAmount != null && mollieChargebackAmount > localPayment.AmountChargedBack)
        {
            decimal newChargeback = mollieChargebackAmount.Value - localPayment.AmountChargedBack;
            localPayment.AmountChargedBack = mollieChargebackAmount.Value;
            // Recorded before the save, so the event is stored with the amount it reports.
            await Outbox.RecordAsync(new ChargebackReceived<TKey>(localPayment, newChargeback,
                    localPayment.Currency, localPayment.OwnerId),
                FormattableString.Invariant($"ChargebackReceived:{localPayment.Id}:{mollieChargebackAmount.Value}"), ct,
                withStateSave: true);
            await _db.SaveChangesAsync(ct);
        }

        if (mollieRefundedAmount is not > 0m)
            return;

        // Open refund requests are booked already and may not be in Mollie's total: without adding
        // them, a refund made elsewhere would hide behind them, or take the place of their booking.
        decimal total = mollieRefundedAmount.Value;
        if (await HasOpenRefundAsync(localPayment.Id, ct))
        {
            var listed = await _mollieClient.ListRefundsAsync(localPayment.MolliePaymentId, ct);
            total += await RefundRequests.UnlistedAsync(_db, localPayment.Id, listed, ct);
        }

        if (total > localPayment.AmountRefunded)
        {
            decimal newRefund = total - localPayment.AmountRefunded;
            localPayment.AmountRefunded = total;
            await Outbox.RecordAsync(new ExternalRefundReceived<TKey>(localPayment, newRefund,
                    localPayment.Currency, localPayment.OwnerId),
                // Mollie's own total: the sum with the open requests can repeat after one is withdrawn.
                FormattableString.Invariant($"ExternalRefundReceived:{localPayment.Id}:{mollieRefundedAmount.Value}"), ct,
                withStateSave: true);
            // AmountRefunded is a concurrency token: a refund booked meanwhile fails this save,
            // and Mollie repeats the webhook.
            await _db.SaveChangesAsync(ct);
        }
    }

    private Task<bool> HasOpenRefundAsync(long paymentId, CancellationToken ct) =>
        _db.RefundRequests.AnyAsync(r => r.PaymentId == paymentId && r.MollieRefundId == null
            && r.DiscardedAt == null, ct);

    /// <summary>
    /// Locks or unlocks a priced subscription from its stored payments, never from the status
    /// change alone: <c>past_due</c> while a failed priced payment is not settled, active again once
    /// none is. A paid settlement also moves the paid cycle forward to the one it settles, and moves
    /// the Mollie subscription to the mandate it was paid with.
    /// </summary>
    private async Task ReconcileDefaultAsync(Subscription<TKey> subscription, Payment<TKey> payment, CancellationToken ct)
    {
        // On Managed the price lives on the order item, not the subscription; its charges carry
        // their net on the payment row, which is what OutstandingAsync counts.
        if ((!NativeSubscriptions.IsPriced(subscription) && _options.BillingEngine != BillingEngineType.Managed)
            || (subscription.Status != SubscriptionStatus.Active && subscription.Status != SubscriptionStatus.PastDue))
        {
            return;
        }

        if (payment.Status == "paid" && payment.SettlesPaymentId.HasValue)
        {
            var settled = await _db.Payments.FindAsync([payment.SettlesPaymentId.Value], ct);
            if (settled?.AmountNet != null
                && (subscription.CycleStartedAt == null || settled.CreatedAt > subscription.CycleStartedAt))
            {
                subscription.CycleStartedAt = settled.CreatedAt;
                subscription.CycleValueNet = settled.AmountNet + settled.CreditNet;
                await _db.SaveChangesAsync(ct);
            }

            if (subscription.Status == SubscriptionStatus.PastDue && !subscription.EndsAt.HasValue
                && !string.IsNullOrEmpty(payment.MollieMandateId)
                && NativeSubscriptions.IsRegistered(subscription) && !string.IsNullOrEmpty(subscription.MollieCustomerId))
            {
                try
                {
                    await _mollieClient.UpdateSubscriptionMandateAsync(subscription.MollieCustomerId,
                        subscription.MollieSubscriptionId!, payment.MollieMandateId, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    LogMandateSwitchFailed(subscription.Id, ex);
                }
            }
        }

        var outstanding = await NativeSubscriptions.OutstandingAsync(_db, subscription.Id, ct);
        if (outstanding.Count > 0 && subscription.Status == SubscriptionStatus.Active)
        {
            subscription.Status = SubscriptionStatus.PastDue;
            subscription.PastDueSince = _time.GetUtcNow();
            subscription.DunningRemindersSent = 0;
            bool neverPaid = !await _db.Payments.AnyAsync(
                p => p.SubscriptionId == subscription.Id && p.Status == "paid", ct);
            // Recorded before the save: the state change and its event are stored together.
            await Outbox.RecordAsync(
                new SubscriptionPastDue<TKey>(subscription, outstanding[^1], subscription.OwnerId) { NeverPaid = neverPaid },
                $"SubscriptionPastDue:{subscription.Id}:{subscription.PastDueSince.Value.UtcTicks}", ct,
                withStateSave: true);
            await _db.SaveChangesAsync(ct);
        }
        else if (outstanding.Count == 0 && subscription.Status == SubscriptionStatus.PastDue)
        {
            // Cancelled while past_due: settling the debt does not bring it back.
            long? pastDueSince = subscription.PastDueSince?.UtcTicks;
            subscription.Status = subscription.EndsAt.HasValue ? SubscriptionStatus.Cancelled : SubscriptionStatus.Active;
            subscription.PastDueSince = null;
            subscription.DunningRemindersSent = 0;
            await Outbox.RecordAsync(new SubscriptionPaymentRecovered<TKey>(subscription, payment, subscription.OwnerId),
                $"SubscriptionPaymentRecovered:{subscription.Id}:{pastDueSince}:{payment.Id}", ct,
                withStateSave: true);
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Creates the local record of a payment Mollie made for a registered subscription, at the
    /// net and tax rate stored on the subscription. Null when no local subscription has that
    /// Mollie id.
    /// </summary>
    private async Task<Payment<TKey>?> RecordCyclePaymentAsync(
        Mollie.Api.Models.Payment.Response.PaymentResponse molliePayment, CancellationToken ct)
    {
        var subscription = await _db.Subscriptions
            .FirstOrDefaultAsync(s => s.MollieSubscriptionId == molliePayment.SubscriptionId, ct);
        if (subscription == null)
            return null;

        // Mollie created this payment after the subscription ended: a cancellation at Mollie that
        // failed (an upgrade reports it in Incomplete). Cancel again; the payment is still
        // recorded, and OrderPaymentPaid carries the ended subscription for the consumer to refund.
        if (subscription.EndsAt.HasValue && molliePayment.CreatedAt > subscription.EndsAt.Value
            && !string.IsNullOrEmpty(subscription.MollieCustomerId))
        {
            LogChargedAfterEnd(subscription.Id, molliePayment.Id);
            try
            {
                await _mollieClient.CancelSubscriptionAsync(subscription.MollieCustomerId,
                    molliePayment.SubscriptionId!, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                LogCancelAgainFailed(subscription.Id, ex);
            }
        }

        decimal charged = molliePayment.Amount.Value;
        decimal? net = subscription.PriceNet;
        if (subscription.PriceNet.HasValue)
        {
            decimal expected = NativeSubscriptions.GrossPerCycle(subscription);
            if (charged != expected)
            {
                LogCycleAmountMismatch(subscription.Id, charged, expected);
                // Another amount than the stored price, as after a swap: book what was charged.
                net = Math.Round(charged / (1m + (subscription.TaxRatePercent ?? 0m) / 100m), 2,
                    MidpointRounding.AwayFromZero);
            }
        }

        var payment = new Payment<TKey>
        {
            CreatedAt = _time.GetUtcNow(),
            OwnerId = subscription.OwnerId,
            SubscriptionId = subscription.Id,
            MolliePaymentId = molliePayment.Id,
            // Recorded as open so that the status comparison below sees the real status as new.
            Status = "open",
            Amount = charged,
            Currency = molliePayment.Amount.Currency,
            AmountNet = net,
            TaxRatePercent = subscription.TaxRatePercent,
            MollieMandateId = molliePayment.MandateId,
        };
        _db.Payments.Add(payment);
        await _db.SaveChangesAsync(ct);
        return payment;
    }

    private async Task<Payment<TKey>?> RecordChargePaymentAsync(PaymentResponse molliePayment, CancellationToken ct)
    {
        if (!MetadataJson.TryDeserialise(molliePayment.Metadata, out var metadata)
            || metadata is null || !metadata.TryGetValue(ChargeRecords.MetadataKey, out var reference))
        {
            return null;
        }

        var charge = await _db.Charges.FirstOrDefaultAsync(c => c.Reference == reference, ct);
        if (charge is null)
        {
            LogChargeMissing(molliePayment.Id);
            return null;
        }

        if (charge.MolliePaymentId == molliePayment.Id)
            return null; // recorded, with its events

        decimal amount = molliePayment.Amount.Value;
        if (charge.MollieCustomerId != molliePayment.CustomerId || charge.Amount != amount
            || charge.Currency != molliePayment.Amount.Currency)
        {
            LogChargeMismatch(molliePayment.Id, charge.Id);
            await Outbox.RecordAsync(
                ChargeRecords.Unresolved(charge, $"Payment {molliePayment.Id} does not fit the stored charge."),
                $"ChargeMismatch:{molliePayment.Id}", ct);
            await _db.SaveChangesAsync(ct);
            return null;
        }

        // Left open so that the status comparison sees the real status as new. One attempt: on a
        // concurrent write Mollie delivers again.
        var (payment, _, _) = await ChargeRecords.RecordAsync(_db, charge, molliePayment.Id, "open",
            _time.GetUtcNow(), () => Outbox, _logger, attempts: 1);
        return payment;
    }

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Payment {MolliePaymentId} names a one-off charge that is not stored; not recorded. "
            + "Check it in the Mollie dashboard: the database may have been restored or belong to another environment")]
    private partial void LogChargeMissing(string molliePaymentId);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Payment {MolliePaymentId} does not fit the stored charge {ChargeId}; not recorded. "
            + "Compare customer, amount and currency in the Mollie dashboard with cashier_charges; refund it if it is not owed")]
    private partial void LogChargeMismatch(string molliePaymentId, long chargeId);

    /// <summary>
    /// Registers a priced MollieNative subscription at Mollie once the payment that activated it
    /// is paid. Idempotent: it does nothing for a subscription that is already registered, has
    /// no price, or runs on the Managed engine.
    /// </summary>
    /// <summary>Mollie answered 404: from the API client, or from the in-memory fake.</summary>
    private static bool IsNotFound(Exception ex) => ex switch
    {
        Mollie.Api.Client.MollieApiException { Details.Status: 404 } => true,
        Testing.FakeMollieException { Status: 404 } => true,
        _ => false,
    };

    /// <summary>Mollie's creation time as UTC, or nothing when Mollie named none.</summary>
    private static DateTimeOffset? DueDate(DateTimeOffset createdAt) =>
        createdAt == default ? null : createdAt.ToUniversalTime();

    private async Task EnsureRegisteredAtMollieAsync(Payment<TKey> payment, CancellationToken ct)
    {
        if (_options.BillingEngine != BillingEngineType.MollieNative || !payment.SubscriptionId.HasValue)
            return;

        var subscription = await _db.Subscriptions.FindAsync([payment.SubscriptionId.Value], ct);
        var now = _time.GetUtcNow();
        // UpdatedAt is stamped by the system clock, so the age of the claim is measured on it too.
        bool staleClaim = subscription?.MollieSubscriptionId == NativeSubscriptions.RegisteringMarker
            && subscription.UpdatedAt <= DateTimeOffset.UtcNow - NativeSubscriptions.StaleClaim;
        if (subscription == null
            || subscription.Status != SubscriptionStatus.Active
            || subscription.EndsAt.HasValue
            || !NativeSubscriptions.IsPriced(subscription)
            || (!string.IsNullOrEmpty(subscription.MollieSubscriptionId) && !staleClaim))
        {
            return;
        }

        string? mandateId = payment.MollieMandateId
            ?? await NativeSubscriptions.LatestMandateAsync(_db, subscription.OwnerId, ct);
        if (string.IsNullOrEmpty(mandateId))
            return;

        // Claim first. Two webhooks for the same payment can arrive together; the one whose save
        // loses on the concurrency token stops here, before Mollie is asked for anything, instead
        // of registering a second subscription that would charge the customer twice per cycle.
        subscription.MollieSubscriptionId = NativeSubscriptions.RegisteringMarker;
        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return;
        }

        DateTimeOffset start = subscription.TrialEndsAt > now
            ? subscription.TrialEndsAt.Value
            : subscription.CycleStartedAt is { } started
                ? NativeSubscriptions.CycleEnd(subscription, started, _options)
                : BillingCycle.After(now, _options);

        try
        {
            await NativeSubscriptions.StartAtMollieAsync(_mollieClient, _options, subscription, mandateId, start, ct);
        }
        catch
        {
            // Release the claim so Mollie's retry of this webhook can try again.
            subscription.MollieSubscriptionId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
            throw;
        }

        try
        {
            await NativeSubscriptions.SaveRegistrationAsync(_db, _mollieClient, subscription, _logger, ct);
        }
        catch (Exception)
        {
            await ReleaseClaimAsync(subscription);
            throw;
        }
    }

    /// <summary>After a registration that was cancelled again: frees the claim for Mollie's retry.</summary>
    private async Task ReleaseClaimAsync(Subscription<TKey> subscription)
    {
        try
        {
            var entry = _db.Entry(subscription);
            await entry.ReloadAsync(CancellationToken.None);
            if (subscription.MollieSubscriptionId != NativeSubscriptions.RegisteringMarker)
                return;
            subscription.MollieSubscriptionId = null;
            await _db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The claim goes stale and is taken over then.
            LogClaimNotReleased(subscription.Id, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The registration claim on subscription {SubscriptionId} could not be released")]
    private partial void LogClaimNotReleased(long subscriptionId, Exception ex);
}
