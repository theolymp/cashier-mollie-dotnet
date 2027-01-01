# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/), and this project adheres to [Semantic Versioning](https://semver.org/).

## [Unreleased]

### Changed
- The registered `TimeProvider` is now the clock of the whole lifecycle, not only of dunning:
  billing cycles, trials, grace periods, every cancel, resume and upgrade path, webhook dates,
  subscription sync and refund requests. With the default `TimeProvider.System` nothing changes. A
  host that registers another `TimeProvider` for its own purposes now moves billing with it.
- `CreatedAt` of payments, refund requests and outbox events the library writes comes from that
  clock; the other row timestamps still come from the system clock.

### Added
- `Subscription.IsActive`, `OnGracePeriod`, `OnTrial` and `IsEnded` overloads that take the current
  time. The parameterless ones still use the system clock.
- A `RefundService` constructor that takes a `TimeProvider`.

## [0.6.0-beta.13] - 2027-01-01

### Breaking changes since 0.6.0-beta.12
- `IRefundService.RefundAsync` and `RefundCompletelyAsync` require an `idempotencyKey` as their
  second argument.
- **Migration required:** new table `cashier_refund_requests`.
- `Mollie.Api` 5.1.1 is required.

New and optional: `IDunningHold<TKey>` holds back the cancellation for non-payment. Without a
registration nothing changes. Details of all of the above follow.

Not yet run against Mollie's test mode with this Mollie.Api version.

### Added (hold on the cancellation for non-payment)
- `IDunningHold<TKey>`, optional: register one to suspend the dunning job's cancellation of a single
  subscription. `TryAcquireAsync` is asked before any call to Mollie; `null` or an exception leaves
  the subscription as it is until a later pass. Otherwise it returns a lease that is disposed once
  `EndsAt` is saved, so that under a lock of yours a hold cannot be set in between. Without a
  registration nothing changes. Reminders and `HasAccess` are unaffected. No migration. See
  "Dunning" in the README for what your lock has to cover and what stays open.
- Once Mollie has cancelled for non-payment, an abort of the job no longer stops `EndsAt` from
  being saved.

### Changed (crash-safe refunds)
- **Migration required:** new table `cashier_refund_requests`. Add a migration before you deploy;
  no existing column or row changes. (`Refund.Status` is now a concurrency token, which needs no DDL.)
- **Breaking:** `IRefundService.RefundAsync` and `RefundCompletelyAsync` require an idempotency key
  as their second argument. The interface also has `ResumePendingAsync` and `DiscardPendingAsync`.
  `IMollieClientService.CreateRefundAsync` takes `metadata`, and `ListRefundsAsync` is new.
- A process that stops in the middle of a refund no longer loses its record or pays it twice: the
  request is stored first, sent at most once and found again by its metadata at Mollie.
  `RefundRecoveryBackgroundService` (on by default) records what Mollie holds. A request that Mollie
  does not list after a day is reported and needs a person.
- A recorded refund that later fails or is canceled releases its booking (`RefundFailed<TKey>`).
- A refund with an unclear outcome now stays booked and throws `RefundPendingException`; it is no
  longer taken back.
- `SubscriptionCancelled` is no longer dispatched twice when the subscription sync records an
  ordinary cancellation first. An immediate one can still arrive twice.
- New events `RefundFailed<TKey>` and `RefundUnresolved<TKey>`; `EarlyEndResult` and `UpgradeResult`
  have `PendingGross`.

### Changed (Mollie.Api 5)
- **Breaking:** requires `Mollie.Api` 5.1.1 (was 4.20). `IMollieClientService` keeps its signatures and
  still throws `MollieApiException` when Mollie refuses a call, but the Mollie.Api types it returns
  changed. See "Upgrading to Mollie.Api 5" in the README.
- The requests sent to Mollie (URL, fields, amounts, metadata, webhook URL, idempotency key) are
  unchanged. Amounts are now rounded by this library, with the same rule as before: half away from
  zero, to two places, none for JPY and ISK.

### Added
- `ExternalRefundReceived<TKey>`: the webhook reports refunds made outside the library.
- `FirstPaymentPaidAfterCancellation<TKey>`: a first payment paid after its subscription was
  cancelled.
- Subscription sync (`SubscriptionSync:Enabled`, off by default, `MollieNative`) with
  `SubscriptionStoppedAtMollie<TKey>`, for subscriptions Mollie stops without a webhook.
- `FakeMollieClient.SetSubscriptionStatus`.

### Changed
- `Payment.AmountRefunded` is a concurrency token (no schema change).
- `RefundAsync` books the amount before it calls Mollie.
- `ICashierService.CancelAsync` and `CancelImmediatelyAsync` accept a `Pending` subscription.
- Cancelling a `Pending` subscription ends it at once; resuming an ended subscription throws a
  `CashierException`.
- None of this has been run against Mollie's test mode.

### Fixed

- An early end that collides with an upgrade (or a second early end) of the same subscription now
  throws the concurrency conflict instead of refunding the unused days a second time.
- A subscription registered at Mollie whose id cannot be stored, for example because it was
  cancelled during the registration, is cancelled at Mollie again instead of charging unseen.
- A throwing `RefundInitiated` handler no longer makes `RefundAsync` fail after the refund was made.
  The event goes through the outbox. `EarlyEndResult` and `UpgradeResult` count the refunds that
  succeeded when a later one fails.
- A chargeback on a paid payment no longer overwrites `Payment.PaidAt`.
- A payment created after a subscription ended is recognised by comparing instants. Before, the
  comparison was off by the host's UTC offset on a host that does not run on UTC.

## [0.6.0-beta.12] - 2026-12-30

### Fixed
- A first payment that Mollie reports as `failed`, `canceled` or `expired` now ends the pending
  subscription (`Cancelled`, `EndsAt` = now). Before, it stayed `Pending` for good. Rows that are
  already stuck are not changed, because Mollie sends no further webhook for them.
- The webhook answers 500, not 200, when processing throws a `CashierException`, and logs it, so
  that Mollie retries.

## [0.6.0-beta.11] - 2026-12-29

### Fixed (order header)
- A webhook now sets `Order.MolliePaymentStatus` and, when paid, `Order.ProcessedAt` on the order of
  that payment. Before, the order of a one-off charge never left the state it was created in.

### Changed (Managed: tax rate unset)
- **Breaking:** `Managed` payments carry `TaxRatePercent = null` instead of 0. The engine adds no tax
  and does not know the rate; 0 read like a 0 % invoice. Rows written earlier keep their 0.

### Added (sample: request signing)
- The sample signs its Mollie calls when `CashierMollie:RequestSigningPrivateKey` is set, and the
  test-mode run explains a 401. The messages for a rejected key now also name unsigned requests.
  The library itself does not sign.

### Fixed (rejected API key)

- **A rejected API key (401/403) was booked as a refused payment.** The Managed engine consumed the
  due item, wrote a failed payment, set the subscription `past_due` and counted a coupon cycle. Now
  nothing is changed: the run stops, logs `Critical` and throws
  `MollieCredentialsRejectedException` (also from one-off charges). Items that were booked this way
  by an earlier version stay as they are.
- `HasValidMandateAsync` throws the same error instead of returning `false`.
- At start the library asks Mollie once, in the background, whether the key is accepted, and logs
  `Critical` if it is not.

### Added (Managed, skipped billing is visible)

- Meter `CashierMollie`, counter `cashier.billing.skipped`: counted on every run for each due order
  item that was not billed, tagged `reason` (`past_due`, `cancelled`, `pending`, `no_customer`,
  `no_mandate`, `unpriced`, `in_flight`, `lookup_failed`, `failed`), and for each active
  subscription that has no pending item left (`no_pending_item`, with a new warning).

### Fixed (Managed, one failing item)

- **An event handler that threw while a charge failed stopped the whole run**, so later due
  subscriptions were not billed, on every run. Each item is now processed on its own.

### Fixed (Managed, existing mandate)

- **A customer who already had a mandate was never charged.** Such a subscription starts `active`
  with no local payment, and the Managed engine looked for the mandate only there, so it skipped the
  due item on every run. It now asks Mollie for the customer's newest valid mandate. **After the
  upgrade, items skipped this way are charged once**; the next cycle counts from that day.

### Fixed (SQLite)

- **The Managed engine now runs on SQLite.** `ProcessDueItemsAsync` threw `InvalidOperationException`
  before charging anything: EF Core's SQLite provider cannot compare or order a `DateTimeOffset`.
  The coupon lookup had the same limit. Other providers keep the due check in SQL.

### Changed (breaking)

- **One-off charges are durably idempotent.** `NewCharge(owner, amount, idempotencyKey)` requires a
  key; `WithIdempotencyKey` is removed. The key is stored in the new table `cashier_charges` before
  Mollie is called (**migration required**, no existing row changes). A repeat returns the same
  charge however late, other content throws `ChargeConflictException`, an unknown outcome throws
  `ChargeUnresolvedException` and is looked up at Mollie before anything is sent again. New event
  `ChargeUnresolved<TKey>`. `cashier_charge` is a reserved metadata key. Not inside a database
  transaction. Before, a repeat after Mollie's hour, or without a key, charged again. Amounts with
  more than two decimal places are refused, and `RequiresAction` is true only with a `CheckoutUrl`.
- A one-off charge Mollie reports `paid` or `failed` at once now gets `PaidAt` or `FailedAt`.
- Every unclear one-off charge is logged as an Error that says what to do, also a lost answer and
  a second payment, which were silent without an event handler. Upgrade and rollback: see
  "Database Schema" in the README.
- `Managed`: metadata of a subscription created through checkout now reaches its cycle charges. New
  nullable column `cashier_subscriptions.Metadata` (**migration required**). Subscriptions already
  waiting for their checkout have none.
- A `408` from Mollie no longer counts as a refusal, for one-off and `Managed` charges: the outcome
  is unknown.

### Removed (breaking)

Everything here was offered and had no effect.

- The events `BalanceTurnedStale`, `MandateUpdated`, `OrderInvoiceAvailable`,
  `OrderPaymentFailedDueToInvalidMandate`, `RefundFailed` and `RefundProcessed`: never raised.
  Delete the handlers. A failed charge raises `OrderPaymentFailed`, a refund `RefundInitiated`.
- `IInvoiceGenerator<TKey>` and `NullInvoiceGenerator<TKey>`: never called. Create invoices in
  your `OrderPaymentPaid<TKey>` handler.
- `CashierMollieOptions.Locale` and `CashierMollieOptions.ApiKey`: never read. A leftover
  `CashierMollie:Locale` is ignored. If your own code passes `CashierMollie:ApiKey` to
  `AddMollieApi()`, keep the setting and read it from `IConfiguration`.

### Fixed

- `Managed`: a swap to another plan without `SwapOptions.UnitPrice` now throws `CashierException`;
  before, the next cycle was silently charged at the old price.
- `Managed`: a cycle that a coupon discounts to 0 no longer sends a payment of 0.00 to Mollie. It is delivered without a payment and the subscription goes on.
- `MollieNative`: a cycle payment at the old price that arrives after a plan swap no longer switches the plan early or books the new net; a late payment of an older cycle no longer restarts the running one.
- **A throwing `SubscriptionCreated` handler no longer makes a create throw after the subscription
  is saved.** This applies to the MollieNative trial with a mandate (already registered at Mollie by
  then), MollieNative mandate-only, and Managed with a mandate. A caller that retried such a create
  made a second subscription; on the trial path Mollie would later charge both. The event is now
  stored in the same save as the activation and dispatched through the outbox, so a failed handler
  is retried. A handler's timeout (`TaskCanceledException`) counts as a failed handler; only the
  caller's own cancellation goes through. **Behaviour change with the outbox off:** the handler's
  exception is now logged instead of thrown, as on the paths that charge.
- **The default engine's outbox follows a registered `TimeProvider`.** `MollieBillingEngine` took
  the system clock for the lease and retry delay of its recorded events, while `ManagedBillingEngine`
  already took the registered one. A new constructor overload takes the clock; `AddCashierMollie`
  uses it. The constructor without a `TimeProvider` remains and keeps the system clock.
- **A webhook that stopped right after saving the payment's new status no longer loses its
  events.** `OrderPaymentPaid`, `OrderPaymentFailed`, `FirstPaymentPaid`, `FirstPaymentFailed` and
  `SubscriptionCreated` were stored in a later save; Mollie's repeat of the webhook found the
  status already stored and recorded nothing. They are now stored in the same save as the status,
  and the activation of a pending subscription goes into that save too (before, a failed
  activation save left the subscription pending for good, as the repeat saw nothing new). Events
  of one call are now dispatched in this order: those of the status change first, then
  `SubscriptionPastDue`/`SubscriptionPaymentRecovered`, then `ChargebackReceived`. An outbox row
  stored earlier in the call is refreshed before dispatch, so a redelivery reports the same state as
  the live dispatch did.

### Added

- `SwapOptions.UnitPrice` (`Managed`): the price of the new plan, charged from the next cycle.
- **`ChargeLookupFailed<TKey>` event and the option `ChargeLookupMaxAttempts` (default 24).** When a
  Managed cycle charge was interrupted and Mollie cannot be asked whether its payment exists that
  many passes in a row, the engine dispatches this event once per item, with the order item,
  subscription, Mollie customer id, attempt count and last error. Before, it only logged an Error on
  every pass. The item still stays due and uncharged; later passes keep asking and record the
  payment once Mollie answers. The count lives in the existing `MolliePaymentStatus` column
  (`charging:<n>`, then `charging:reported`): no migration. Additive: no existing signature changed.

### Changed

- **The reserved metadata key `cashier_order_item` is refused** (`ArgumentException`) by
  `WithMetadata` on the charge and subscription builders and by both engines'
  `CreateSubscriptionAsync` (`SubscriptionOptions.Metadata`), before anything is sent to Mollie. The Managed engine finds an interrupted cycle charge
  at Mollie by that key; a consumer payment carrying an item's reference could be recorded as the
  cycle charge, and the cycle would never be billed.

### Fixed

- **The interrupted-charge lookup no longer pages without end.** `FindCustomerPaymentAsync` reads at
  most 20 pages of 250 payments inside its window, and stops when Mollie names the same page twice
  or a next page without a cursor. In each case it throws instead of answering "not found": "not found" lets the engine charge
  again, an exception leaves the item due and uncharged (logged as Error).

## [0.6.0-beta.10] - 2026-12-12

### Fixed

- **A Managed cycle charge interrupted after Mollie accepted it is no longer charged again an hour
  later.** If the process stopped between Mollie's answer and the save, the item stayed due; the
  Idempotency-Key covered a repeat within Mollie's hour only, after that the customer was charged
  twice. The claim now marks the item as being charged (`MolliePaymentStatus = "charging"`, an
  existing column: no migration), and the next pass that finds the mark looks the payment up at
  Mollie and records it instead of charging. If Mollie cannot be asked, the item waits for the next
  pass. Every Managed cycle charge now carries the reserved metadata key `cashier_order_item`
  (`ManagedBillingEngine<TKey>.ChargeMetadataKey`) for this lookup; a consumer key of the same name
  is overwritten in what is sent to Mollie, not in the stored item. A recovered charge is recorded
  with the amount Mollie holds. An item interrupted under an earlier version carries no mark and is
  not covered.

- **A mandate charge that Mollie answers as `paid` or `failed` at once now dispatches
  `OrderPaymentPaid` or `OrderPaymentFailed`.** The webhook reports a status only when it changes,
  and these charges were stored with their final status, so neither event was ever dispatched (a
  card charged or declined immediately). The code that stores the status now dispatches the event,
  once: `ChargeBuilder` with a mandate, the first cycle and an upgrade on MollieNative, and each
  Managed cycle charge.
- **A throwing event handler no longer fails a subscription call after the charge.** MollieNative
  `CreateSubscriptionAsync` with a mandate and `UpgradeAsync`, and each Managed cycle charge,
  record their events in the event outbox: the handler's exception is logged and the event
  dispatched again later. On MollieNative `SubscriptionCreated` now follows the registration at
  Mollie. A throwing `OrderProcessed` handler on Managed no longer loses the event.
- **The outbox can redeliver `SubscriptionUpgraded`.** Its serializer dropped all model-typed
  properties, also from the `UpgradeResult` the event carries, so the stored event could not be
  read back. Only navigations of entities are dropped now.
- **A throwing event handler no longer makes `ChargeBuilder.CreateAsync` throw after the charge.**
  Its events (`OrderCreated` and the payment event) go through the event outbox: the handler's
  exception is logged and the event dispatched again later. Before, a caller that retried the
  failed call charged the customer a second time. The order is now created after the Mollie call.
- **A chargeback no longer dispatches `OrderPaymentPaid` again.** Mollie keeps a charged-back
  payment's status `paid`, and the webhook dispatched the status event on every call with
  something new, so a handler that grants access on `OrderPaymentPaid` granted it again when
  the money was taken back. Status events (`OrderPaymentPaid`, `OrderPaymentFailed`) now fire
  only when the status changed; `ChargebackReceived` is unchanged.

### Changed

- **EF Core 10.0.15 -> 10.0.16**, the December 2026 servicing release. **Consumers need EF Core
  10.0.16 or later** (the package now depends on `Microsoft.EntityFrameworkCore.Relational` >= 10.0.16;
  a consumer that references 10.0.15 directly gets NU1605, package downgrade, an error by default). This package does not depend
  on the packages named in CVE-2026-128145 (GHSA-jhxf-6qff-p2jg: `System.Text.Json`,
  `Microsoft.Bcl.Cryptography`, `System.Formats.Cbor`), directly or transitively. It does use
  `System.Text.Json` from the shared .NET runtime, so update the runtime your application runs on
  to 10.0.16 or 11.0.1: a package update does not do that.
- **A throwing webhook handler no longer loses events.** The webhook records its events in an
  outbox and dispatches them after saving. A handler that throws is logged; the events after it
  in the same call are still dispatched, and the failed one is dispatched again later (one
  minute, doubling, at most one hour, `Outbox:MaxAttempts` tries). The webhook no longer answers
  500 for a handler exception. The same event recorded twice is dispatched once. Delivery is at
  least once. `Outbox:Enabled = false` restores the old behaviour.

### Added

- **`IMollieClientService.FindCustomerPaymentAsync`**, a default interface member: finds a customer's
  payment by a metadata value. Your own `IMollieClientService` keeps compiling; without an
  implementation, an interrupted Managed charge is left uncharged instead of looked up.
- **`FakeMollieClient` stores payment metadata** and gains `ForgetIdempotencyKeys()`, which acts as
  Mollie's one-hour window passing.

- **`IChargeBuilder.WithIdempotencyKey(key)`.** Sent to Mollie as Idempotency-Key, bound to payer,
  amount and currency. A repeated `CreateAsync` with the same key within Mollie's hour returns the
  charge already recorded instead of charging again. A default member of `IChargeBuilder<TKey>`: an
  own implementation keeps compiling, and its `WithIdempotencyKey` throws `NotSupportedException`
  until it implements the member.
- **Event outbox:** new table `cashier_outbox_events` (**needs a migration**; it only adds the
  table), entity `OutboxEvent`, `OutboxService<TKey>` (public `ProcessAsync` for a consumer's own
  scheduler), `OutboxBackgroundService<TKey>` and `CashierMollieOptions.Outbox`
  (`Enabled`, `CheckInterval`, `MaxAttempts`, `RetentionDays`). Dispatched rows are deleted after
  `RetentionDays` (default 30); rows not dispatched stay. Without the table the webhook logs an error and
  dispatches directly, without retry: migrate first, or set `Outbox:Enabled = false`.

- **`ChargeRecordingFailed<TKey>`** (`Managed` engine): dispatched when Mollie accepted a charge
  for an order item and storing it locally failed. Carries the order item, subscription, Mollie
  payment id, amount and currency. Before, this case had only an Error log. A failure after the
  charge was stored (order number, an `OrderProcessed` handler) dispatches nothing and is logged.
  A throwing handler of this event is logged, not rethrown.

## [0.6.0-beta.9] - 2026-11-30

### Migration required

- **`cashier_order_items.RowVersion`** (`bigint` on PostgreSQL, not null, default 0). Run
  `dotnet ef migrations add` against your context and apply it; existing rows get 0 and are not
  rewritten. Without the column every Managed billing pass fails on the first item.

### Added

- **Dunning follows a registered `TimeProvider`.** Register your own (`FakeTimeProvider` in tests)
  and the dunning clock follows it: when a subscription becomes `past_due` (webhook and Managed
  refusal), the reminder and cancel days, and `HasAccess`. Billing cycles, trials and the end
  date of a plain cancellation still read the system clock, so start a fake clock at the current
  time and only move it forward. `AddCashierMollie` registers `TimeProvider.System` only if none is registered; the
  constructors without a `TimeProvider` remain.

### Fixed

- **Managed: a failure after the charge is no longer reported as a failed payment.** When Mollie
  has accepted a charge and something after it throws (saving it, the order number, a handler of
  `OrderProcessed`), the engine used to dispatch `OrderPaymentFailed` for a payment that exists.
  It now logs an Error with the Mollie payment id and dispatches nothing.
- **Managed: two instances no longer charge the same order item.** Before charging, an instance
  claims the item by saving it with its new `RowVersion` as a concurrency token; the instance
  whose save fails skips the item without calling Mollie. An instance that loads the item only
  after another one claimed it sends the same `Idempotency-Key`, so Mollie returns the same
  payment (or 409 while the first request runs), and only one of the two records it. The key
  now covers the gross amount instead of the net, so a coupon consumed in between does not
  change it. A coupon cycle is consumed only after the charge is recorded, by the instance that
  recorded it; a failure there is logged and no longer reported as a failed payment. A status a
  webhook stores while a charge runs is kept: the charge's own save reloads the subscription
  instead of writing its older copy back.
- **Managed: a charge is no longer made twice when its answer is lost.** Each recurring charge is
  sent with a Mollie `Idempotency-Key` derived from its order item, so a repeat within Mollie's
  one-hour window returns the first payment instead of creating a second one. That covers a
  timeout, network error or Mollie 5xx (now retried once at once, with the same key; 429 is not
  retried) and a process that dies after Mollie accepted the charge but before it was saved (the
  next pass, if within the hour). The key also covers the customer, mandate and amount, so a
  charge that changed in between is not answered with the earlier payment. A crash noticed later
  than an hour after the charge can still charge twice.
- **Managed: a 409 from Mollie is no longer recorded as a refused charge.** Mollie answers 409
  while a request with the same key is still running, which may yet create the payment; the item
  now stays due instead of becoming a debt. No API or schema
  change; `IMollieClientService` keeps its shape, and a custom implementation of it receives no
  key (it is sent by the built-in `MollieClientService`).

## [0.6.0-beta.8] - 2026-11-24

### Added

- **Dunning on `Managed`**, with the same schedule as on `MollieNative` (reminders on days 3 and 7,
  access until day 7, cancellation on day 14, off by default). On the cancel day the subscription
  ends locally; nothing is registered at Mollie on this engine. The job is now registered for both
  engines.
- `PayOutstandingAsync` on `Managed` (it threw `NotSupportedException`): a checkout for the oldest
  failed charge, which also creates a new mandate for the next order item.

### Changed

- **Behaviour change on `Managed`: every charge is now a row in `cashier_payments`** (net amount,
  mandate, Mollie status), so the webhook finds it. Before, the webhook ignored Managed charges, so
  a charge that failed after Mollie accepted it went unnoticed. Queries that count payments see
  these rows; `OrderPaymentPaid` and `OrderPaymentFailed` now also arrive from the webhook for them.
  No schema change.
- **A failed charge on `Managed` is no longer retried.** It puts the subscription `past_due` and
  dispatches `SubscriptionPastDue`; the order item is consumed and later cycles wait until the debt
  is settled. A charge Mollie refuses outright is recorded as a failed payment whose id starts with
  `refused_`. Before, the item stayed unconsumed and was charged again on every processing pass,
  without limit. Only a 4xx answer other than 429 counts as a refusal: after a timeout, a 5xx or a
  429 the payment may exist, so the item stays unconsumed for the next pass, as before. A coupon
  cycle is spent on a refused charge, because the debt is the discounted amount. Once the debt is
  settled, the waiting order item is charged on the next pass.

## [0.6.0-beta.7] - 2026-11-23

### Added

- **Dunning on `MollieNative`** (`CashierMollie:Dunning`, off by default). A background job
  dispatches `DunningReminderDue<TKey>` on the reminder days (default 3 and 7) after a subscription
  became `past_due`, and on day 14 cancels it at Mollie and dispatches
  `SubscriptionCancelledForNonPayment<TKey>`; the debt stays payable. Nothing is charged again
  automatically. Each step is claimed through the row's concurrency token, so several instances
  dispatch a reminder once.
- `ICashierService.HasAccess(subscription)`: active, cancelled but not ended, or `past_due` within
  `Dunning:GraceDays` (default 7). A `past_due` row without `PastDueSince` has no access until the
  job fills the date in from its oldest outstanding payment.
- Columns `cashier_subscriptions.PastDueSince` (`datetimeoffset` null) and `DunningRemindersSent`
  (`int`, default 0): add a migration. The webhook sets and clears them.

## [0.6.0-beta.6] - 2026-11-21

### Added

- A `past_due` subscription can be cancelled (`CancelAsync` / `CancelImmediatelyAsync`). Mollie
  stops charging at once and the subscription ends now, but it stays `past_due`: the outstanding
  amount is still owed and payable through `PayOutstandingAsync`. Paying it makes the subscription
  `cancelled`, not active, and registers nothing at Mollie. `SubscriptionCancelled` carries the
  subscription with `Status == past_due` in this case, so a consumer can keep its dunning open.

### Fixed

- Resuming a cancelled subscription claims the row before it registers anything at Mollie. Two
  resumes at once (or a resume racing a cancel) used to register two Mollie subscriptions, and the
  one whose id was not stored charged every cycle. The loser now gets a `CashierException`. If
  Mollie fails, the subscription stays cancelled with its old id. If the save after Mollie fails,
  the new Mollie subscription is cancelled again (logged Critical if that fails too).
- A synchronous `SaveChanges()` on `CashierDbContext` now bumps `RowVersion` and `UpdatedAt` like
  `SaveChangesAsync()`. Before, it skipped the concurrency check.

## [0.6.0-beta.5] - 2026-11-20

### Fixed

- The webhook answers 200 for a payment id Mollie does not know (404) and logs it at Debug,
  instead of 500. It is reachable by anyone, so such an id is a guess, not a failure to retry.
  Every other error (401, 5xx, timeout) still answers 500, so Mollie retries.

### Added

- `SubscriptionPastDue.NeverPaid`: true when the subscription has no paid payment, i.e. the first
  debit from an existing mandate failed. `past_due` means "unpaid", not "dunned"; the flag lets a
  consumer skip dunning for a sign-up that never went through. The status itself is unchanged.

## [0.6.0-beta.4] - 2026-11-17

### Changed -- the cycle is a calendar month
- **`MollieNative` charges monthly**: the new `CashierMollieOptions.Interval` defaults to
  `BillingInterval.Month`, sent to Mollie as `"1 month"` instead of `"30 days"` (12 charges a year,
  not 12.17). Mollie charges on the start date's day, or the month's last day where it is shorter;
  that day is stored as `cashier_subscriptions.CycleAnchorDay` (new, `int` null), so a late SEPA
  debit does not move the cycle's end. Cancel, resume and registration follow it.
- **The unused value is prorated over the days of the running month** (28 to 31), not over 30:
  `net x remaining whole days / days of the cycle`. `BillingCycle` holds the rules
  (`End`, `RemainingDays`, `After`, `MollieInterval`); `Money` is unchanged.
- `Interval = Days` with `CycleDays` keeps fixed cycles, for a short test run.
- A cycle Mollie charges starts on its due date (the day Mollie created the charge), not on the
  day a late SEPA debit was reported paid. A first cycle from the 29th to 31st runs to the clamped
  day and is prorated over its own length (31 January to 28 February: 28 days).
- Subscriptions registered at Mollie as `"30 days"` before this change keep that interval at Mollie
  while the library now computes months; none exist in a released consumer (checkout was off).
- Schema: `cashier_subscriptions.CycleAnchorDay` (`int`, null). Additive.

### Changed
- `FakeMollieException.Status` carries the HTTP status Mollie would answer with (404 unknown resource,
  422 refused request), so error handling can branch on it as on `MollieApiException.Details.Status`.

## [0.6.0-beta.3] - 2026-11-16

### Added -- an in-memory Mollie for tests
- Namespace **`CashierMollie.Testing`** in this package: `FakeMollieClient`, an
  in-memory `IMollieClientService` for a consumer's tests (`services.AddFakeMollie()`). The test
  settles payments (`SetPaymentStatus`) and runs subscription cycles (`ChargeSubscription`); the
  fake enforces mandate, refund-limit, description and webhook-URL rules as Mollie does.

## [0.6.0-beta.2] - 2026-11-14

### Added -- payment default and termination for good cause
- **A failed cycle payment locks the subscription.** It becomes `past_due` (not active) and
  `SubscriptionPastDue<TKey>` is dispatched. `ICashierService.PayOutstandingAsync` creates a
  checkout for the oldest failed amount, as a first payment with a new mandate; once paid, the
  Mollie subscription is moved to that mandate, and when nothing is outstanding the subscription is
  active again (`SubscriptionPaymentRecovered<TKey>`). A grace period is the consumer's decision.
- The lock is derived from the stored payments on every webhook, not from the status change, so a
  retried webhook still locks or unlocks. A SEPA debit reported paid and failing later loses its
  `PaidAt` and becomes outstanding and payable. A failed checkout of a subscription that never
  started is no debt. A paid settlement makes the settled cycle the paid one. A second
  `PayOutstandingAsync` hands out the open checkout instead of a second one.
  `GetOutstandingPaymentsAsync` lists what is owed.
- **`ICashierService.CancelImmediatelyWithRefundAsync`** ends a subscription now and refunds the
  unused whole days of its paid cycle; the `EarlyEndResult` reports anything that could not be
  refunded instead of throwing after the end. An ordinary cancellation still refunds nothing.
- Schema: `cashier_payments.SettlesPaymentId` (`bigint`, null, indexed).

## [0.6.0-beta.1] - 2026-11-14

Prerelease so that a consumer can integrate the 0.6.0 billing before it is final. 0.6.0 itself
follows a run against Mollie's test mode, once it is measured how Mollie books an amount change in
the middle of a cycle.

### Breaking -- MollieNative now charges recurring money
Up to 0.5.0 the default engine registered nothing at Mollie: after the mandate payment no further
charge was ever made. From 0.6.0 a subscription with a price is registered at Mollie and charged
every `CycleDays` days (default 30). What reaches you:

- **Prices are required.** Creating a subscription resolves its plan through the new
  `IPlanPriceResolver<TKey>`. The default reads `CashierMollie:Plans:{plan}` (`Amount` net,
  `Description`, optional `TaxRatePercent`, else `DefaultTaxRatePercent`) and throws for a plan it
  does not find, rather than charging a guess. Register your own resolver to price per owner.
- **The first payment is the first cycle.** Without a mandate the checkout takes the full gross
  price instead of `PaymentMethodUpdateAmount`; on a trial it still takes only that check, and
  Mollie's first charge falls on the trial's end. With a mandate the first cycle is charged from it
  and the subscription is active at once.
- **A swap is a downgrade at the end of the paid cycle.** The new price goes to Mollie at once, and
  `Plan` follows when the next charge is paid (`NextPlan` until then). Before, a swap renamed the
  plan and Mollie received an empty update.
- **Cancel** ends a priced subscription with its paid cycle instead of `GracePeriodDays`, and stops
  Mollie at once; resume registers it again.
- Mandate-only subscriptions and those created before 0.6.0 carry no price and behave as before.
- `IMollieClientService.CreateSubscriptionAsync` takes a `startDate`; the engine and webhook
  service constructors take the new dependencies (`IPlanPriceResolver<TKey>`, `IRefundService<TKey>`;
  options and a logger for the webhook). Both are DI-registered, so `AddCashierMollie` callers need
  no change.

### Added -- upgrades, repricing, money arithmetic
- **`ICashierService.UpgradeAsync`** replaces subscriptions with a new one now. The unused value of
  each (`net x remaining whole days / CycleDays`, current day used, to the cent half away from zero)
  is credited net against the new price, the rest is charged from the mandate, and a surplus is
  refunded onto the payments behind it instead of being held. `UpgradeOptions.OffsetCredit = false`
  refunds everything and charges the full price, for a changed tax treatment. The result, also
  dispatched as `SubscriptionUpgraded<TKey>`, carries every line an invoice needs.
- **`ICashierService.RepriceAsync(ownerId)`** re-resolves an owner's subscriptions and sends a
  changed amount to Mollie from the next charge, because the resolver is not called before each
  recurring charge.
- **Payments Mollie makes on its own are recorded.** Before, the webhook ignored any payment it did
  not create; none arrived, since nothing was registered.
- **`Money`**: `Gross`, `RemainingWholeDays`, `Prorate`, `RoundCents` -- the rules for the invoice.
- A resolved currency other than `Currency` is rejected.
- Not measured yet: how Mollie books an amount change in the middle of a cycle. A cycle payment at
  an unexpected amount is recorded and logged as a warning.
- **After the charge nothing is thrown.** Once an upgrade has charged the customer, every local
  record is saved before the next call to Mollie; a failing registration, cancellation or refund
  is logged and listed in `UpgradeResult.Incomplete`. Registration is retried by the webhook of the
  payment, or by `RepriceAsync`, which also registers an active paid subscription missing at
  Mollie. Two concurrent webhooks register one Mollie subscription, not two (a claim on the
  concurrency token). A cancelled subscription keeps its Mollie id, so a payment under way still
  finds it, and a payment Mollie creates after the end date makes the webhook cancel again.
- Subscription names stay unique per owner over every row, ended ones included: an upgrade needs a
  name the owner has never used, and is refused before the charge otherwise.

### Schema -- a migration is needed
- `cashier_subscriptions`: `PriceNet`, `TaxRatePercent`, `CycleValueNet` (`decimal(18,4)`, null),
  `Description` (`varchar(255)`, null), `ReplacedBySubscriptionId` (`bigint`, null).
- `cashier_payments`: `AmountNet`, `TaxRatePercent` (`decimal(18,4)`, null), `CreditNet`
  (`decimal(18,4)`, not null, default 0).
- Nothing existing is rewritten. Generate it with `dotnet ef migrations add` against your context.

### Added -- target frameworks
- **net11.0 next to net10.0.** The package ships both builds; net10.0 is not dropped, because
  that would force every consumer onto net11.0 at once, and both are supported until 2028-11-14.
  EF Core stays on 10.x for both. Money is identical on the two: net11.0 made `(decimal)double`
  exact, and this library has no floating point anywhere in its source, which is now a test
  rather than a measurement. Every test runs on both frameworks, and one of them proves each run
  executes on the framework it names.

### Changed -- dependencies
- **Mollie.Api 4.18.0 -> 4.20.0**, which reaches you transitively. Its assembly is strong-named
  from 4.20.0 on; the API this library calls is unchanged. Measured before the bump, across
  Mollie.Api 4.18.0 and 4.20.0 on net10.0 and net11.0: the amount string sent to Mollie is the
  same in all four, rounded half away from zero to the currency's own places (`10.005` EUR becomes
  `10.01`, JPY has none). That is now a test, so a later update cannot move a charge by a cent
  unnoticed.
- EF Core 10.0.3 -> 10.0.15. EF Core stays on 10.x while the PostgreSQL provider has no stable 11.

### Fixed -- documentation that ships in the package
- **Four summaries claimed capabilities this library refuses.** Found in the artifact downloaded
  back from nuget.org minutes after 0.5.0 went out: `IBillingEngine.UpdateQuantityAsync` promised
  "seat-based billing" and `SwapPlanAsync` a plan swap without saying the amount is unchanged --
  that interface is public and DI-registered, so it is a reachable entrance with the wrong sign on
  it -- while `ISubscriptionBuilder.WithProration` and `SubscriptionOptions.Prorate` still promised
  proration, although both throw `NotSupportedException`. All four now state the refusal. A test
  pins the class rather than the sentences: a capability phrase may appear in a shipped summary
  only where that summary also names the refusal. 0.5.0 is immutable and keeps the old text.

## [0.5.0] - 2026-11-09

### Changed -- behaviour, breaking on one path
- **The Managed engine's repair path no longer carries a seat count into a charge.** When a
  subscription had no order item at all, the engine built one from the subscription, quantity
  included -- the only path on which `Subscription.Quantity` reached a charge, while three shipped
  XML summaries said no billing path read it. The item is created unpriced, so it looked inert;
  pricing it, the step those summaries prescribe for seats, billed `UnitPrice * seat count`
  (measured: quantity 7, price 9.99, Mollie asked for 69.93). The repair now writes a quantity of
  one, like every other path, so the documented claim is true rather than nearly true.
  **No compatibility switch**, deliberately: seat-based billing is not a feature of this library
  and MollieNative cannot have it, so a silent path into it was an inconsistency. If you relied on
  it, set the quantity on the pending order item together with its price.

### Changed -- supply chain
- **The published assembly no longer carries this repository's absolute build path.** `Pack` now
  passes `-p:PathMap=$GITHUB_WORKSPACE=.`, with the root read from the environment rather than
  typed. Measured: the carrier was exactly one string, the PDB path in the PE debug directory, and
  it travelled into a consumer's release image as `/home/runner/work/cashier-mollie-dotnet/...`.
  CI proves the rewrite on every push with two numbers from one pair of packs -- no absolute path
  *and* a rewritten relative one, because a zero alone cannot tell a mapped path from a debug
  directory that stopped being emitted -- and blocks the release if the package about to be pushed
  still carries one. 0.3.0 and 0.4.0 are published and immutable, so this takes effect from the
  next release.

### Changed -- documentation
- **The README's two set counts are pinned to the code.** It ships inside the package and states
  "23 domain events" and "7 entities across 7 tables", the second also spelled out as "seven
  tables". All five claims were measured correct; they are now compared against the declared event
  set and the EF model on every run, in digits and in words, so the consumer-facing copy cannot
  drift the way the backlog's counts had. No consumer-visible change today.
- **`BACKLOG.md`'s two "declared but inert" sets are pinned by tests.** Both were stale: it called
  `OrderNumberFormat` unread and `OrderProcessed` reserved, under headings counting "Three" and
  "Seven", months after the code, the XML summaries, the README rows and the architecture tests had
  all been corrected together. Each entry now names its set on one paragraph with a fixed prefix,
  and the tests compare that paragraph with the set the code pins -- so the file a contributor
  reads to find open work can no longer disagree with the code. No consumer-visible change.

### Changed -- package metadata
- **The rights holder is named as "the Olymp (Robin Parker)"** in `LICENSE`, in `Authors`, in the
  packed README's credits and, newly, in a `Copyright` field -- the nuspec carried no `copyright`
  element at all before, so that field was empty rather than wrong. `Company` is set to the same
  string, which is where a consumer inspecting the assembly reads it. Verified out of a built
  `.nupkg` rather than off the source. 0.3.0 and 0.4.0 are published and immutable, so this takes
  effect from the next release on. The remaining `TheOlymp` spellings in the package are URLs
  (`projectUrl`, `repository url`, SourceLink), not holder claims, and are left alone.

### Changed -- supply chain
- **The weekly scan timer is checked, not assumed.** A scheduled workflow re-scans the published
  package against an advisory database that moves while the code stands still -- and GitHub
  disables scheduled workflows in public repositories after 60 days without repository activity,
  with nothing going red. CI now reads this workflow's `state` from the Actions API, where
  `disabled_inactivity` is one of its values, and fails when the timer is off; the run's age is
  reported beside it without a verdict, because scheduled runs are delayed and dropped under load
  (measured: a `17 4 * * 1` cron fired at 12:28 UTC). Consumer-visible only in that a release is
  cut from a repository whose dependency scan is known to still be running.

### Changed -- schema, migration required
- **Every `decimal` column now declares `decimal(18,4)`.** Until 0.4.0 none of the 13 money columns
  set a precision, so each provider chose one: unconstrained `numeric` on PostgreSQL, `TEXT` on
  SQLite, `decimal(18,2)` on SQL Server. Measured against a real SQL Server, `11.3862` came back as
  `11.39` while PostgreSQL returned it whole -- the same code storing two different amounts
  depending on where it ran. Four decimal places rather than two: Mollie exchanges amounts with two
  and a calculation needs room beneath them, a proration of 29.99 over 11 days being 11.3862 before
  it is rounded to something chargeable. Set per entity rather than by sweeping the model, because
  `ApplyCashierMollie` runs against the consumer's `ModelBuilder` and a loop over every decimal
  property in it would silently re-type their columns too. Widening on SQL Server, so nothing
  stored there is lost; narrowing an unbounded column on PostgreSQL, which only touches values with
  more than four decimal places -- nothing in 0.4.0 could produce one. **A migration is required**;
  see "Upgrading to 0.5.0" in the README for the per-provider effect.

### Changed -- supply chain
- The licence check now blocks, in three tiers rather than two. The exit code is the tier: `0` free
  (permissive plus `MPL-2.0`), `1` case-by-case (LGPL, EPL, CDDL, MS-PL, MPL-1.x, unknown) reported
  without failing the build, `2` not measured, `3` stop (GPL, AGPL, SSPL, BUSL, proprietary). Only
  `2` and `3` fail. Two tiers was the defect: an LGPL dependency that wants documenting produced
  the same signal as an AGPL one that wants stopping, and a signal that cannot tell those apart
  stops being read. `2` and `3` are deliberately distinct, so "the licence is refused" cannot be
  confused with "the gate knows nothing". Scope is unchanged: only shipped components decide the
  code, and a test-only stop licence is reported loudly without failing.
- The licence gate's self-test asserts the **verdict** its scope guard returns, not just whether
  the guard refused. A shipped component absent from the solution BOM is `2`; an honest subset
  still reaches `0`, `1` or `3` on its own merits; a stop licence that is only in the solution
  stays `0`. The case that was missing is the second one: a guard that answers "not measured" to
  every subset is never wrong and never useful, and the old assertion -- did an exception come out
  -- could not tell the two apart.
- The same self-test now runs those cases through the script's **entry point** rather than through
  `report()`, and covers the argument handling. `report()` raises; the translation into exit 2 is
  `main()`'s, so nothing had ever exercised it. Sabotaging that handler to return 0 -- every
  unmeasurable BOM reported as a pass -- left the previous self-test green.
- Every licence-gate case now pins the run's **output** as well as its exit code, and a
  mis-invocation must print usage. An exit code cannot separate two branches that return the same
  number: deleting the warning that reports a stop-tier licence in the test tree left the self-test
  green, and that warning is the only signal that a vendor EULA is present at all. Eight mutations
  are caught, none of them tripping every check.
- The licence gate's output is now pinned branch by branch, found by deleting each `print` in turn:
  12 of 18 were removable without any test noticing, including the per-component itemisation, the
  component counts a zero has to be read against, and the reason a tier does or does not fail the
  build. One deliberate exception remains, a blank line for spacing. Cases also pin phrases the run
  must **not** emit, and the hand-resolution table is now exercised end to end rather than only per
  component -- including the vendor EULA in the test tree, which passes solely on scope and now has
  to say so.
- The licence gate's never-executed paths are now covered, found by tracing the self-test rather
  than by deleting branches -- the two instruments answer different questions. The three loader
  guards for a missing, empty or unparseable BOM had never run, and each now has to name its own
  cause; the UNKNOWN severity branch had never run either. One guard in the expression splitter is
  unreachable by construction and is marked as such instead of being described as covered.
- The licence gate asserts that exactly one project is packable, the one it scopes to. Adding a
  second packable project now stops the run as "not measured" rather than silently judging the
  first project's dependencies and saying nothing about the second's -- an all-clear over half of
  what ships.

### Changed -- release plumbing
- Publishing uses NuGet trusted publishing (OIDC) instead of a long-lived API key: the job
  exchanges a short-lived credential through `NuGet/login` and runs in a `release` environment,
  where a required reviewer can gate it. `packages: write` is gone -- nothing here pushes to GitHub
  Packages, only to api.nuget.org. **A trusted-publishing policy has to exist on nuget.org before a
  tag is cut**; without one the publish fails loudly, where the API-key path it replaced would have
  produced a green run that published nothing whenever the secret was absent.

### Added
- **The `Managed` engine now writes an order header when it bills an item.** Until now the only
  `new Order<TKey>` was in `ChargeBuilder`, so this engine created order *items* and never a
  header: `Number` never set, `ProcessedAt` never set, `OrderProcessed` never dispatched, and the
  invoice seam with nothing to receive. Additive -- `Order` already had every column and
  `OrderItem.OrderId` was already nullable, so there is **no schema change and no migration**; new
  rows only, nothing rewritten.
  One order per charge rather than per run, because each item is charged with its own Mollie
  payment and an order spanning several could not name the payment that settles it. The money
  columns mirror what was charged: `Subtotal` gross, `Total` net (the amount Mollie was asked
  for), `TotalDue` the same until a webhook reports it paid, and `Total = Subtotal - Discount`.
  `Tax` is 0 deliberately -- no billing path here adds tax to a charge -- and so is `CreditUsed`,
  because credit is a ledger nothing spends yet.
- **`OrderProcessed` is dispatched** when an order has been billed, carrying the order id. It was
  previously declared and raised by nothing; a handler registered before 0.5.0 never ran.
- **`OrderNumberFormat` is read**, filling `Order.Number`, which was previously always null. A
  value that is not a usable format string, or one longer than the 50-character column, leaves the
  number null and logs it rather than failing a billing run -- the charge has already happened by
  then, and an order without a number is the smaller problem. Set it empty to omit numbers.

### Fixed
- **A subscription created through the first-payment checkout flow never billed on the `Managed`
  engine.** Order items were created in one place and only on the direct-activation branch, so a
  subscription activated by the webhook was `Active` with no order item and nothing to bill --
  silently, for as long as it existed. `ProcessDueItemsAsync` now reconciles first: an active
  subscription with no end date and **zero** order items gets one scheduled, priced at 0 like the
  direct path, with `ProcessAt` derived from `CycleStartedAt` so the cycle is measured from the
  payment that started it. Idempotent by construction, and it repairs subscriptions already in that
  state rather than only new ones. Zero items is the condition, not zero *unprocessed* items: a
  subscription billing normally always holds a processed item and its successor.
- **An unpriced order item is no longer sent to Mollie as `0.00`.** `UnitPrice` starts at 0 by
  design, and such an item was charged anyway: Mollie rejected it, the engine dispatched
  `OrderPaymentFailed`, and the item -- never consumed -- returned every cycle forever, reporting a
  failed payment for something that was never a payment. It is now skipped with a stated reason.
  A *priced* item discounted to zero by a coupon is deliberately unchanged.

### Added
- **`OrderItem.Discount` is now written when an item is charged**, so a discounted amount
  reconciles from the row (`UnitPrice * Quantity - Discount`) instead of only from the Mollie
  payment and a log line. The column shipped in earlier versions with **zero** read or write sites
  in the library. Zero on an unprocessed item means "not charged yet", not "no discount", and the
  next cycle's item deliberately does not inherit it.
- **`OrderItem.Metadata` carries a subscription's metadata into every billing cycle.** Recurring
  charges are built from order items, so until now `WithMetadata()` reached the first payment and
  nothing after it. The column holds the serialised JSON the payment carries rather than a second
  representation of it, and the single serialiser is shared with the Mollie client so the two
  cannot drift. Each cycle's item inherits it from the one it replaces. A value that cannot be read
  back as JSON is logged with the item id and the charge goes ahead without it -- the money is
  still owed, and only this library writes that column, so an unreadable value means something
  outside it changed the row. **Note the limit:** an item is scheduled on direct activation, so a
  subscription that goes through the first-payment checkout flow has no item yet and nothing to
  hang metadata on.
- Tests now run against a real PostgreSQL, the provider both known consumers deploy on. SQLite
  covers relational schema creation and SQL translation, which InMemory does not; it does not cover
  translation against the deployed engine, and the same model resolves `decimal` to `numeric` on
  PostgreSQL, `TEXT` on SQLite and `decimal(18,2)` on SQL Server. Five tests pin the schema, that
  the harness really reached PostgreSQL, the one decimal comparison the library performs in SQL,
  optimistic concurrency, and that a `decimal` survives a round trip with more than two decimal
  places -- measured, not inferred from the column type. No Testcontainers and no Docker socket:
  the connection string comes from `CASHIERMOLLIE_TEST_POSTGRES`, CI supplies it from a service
  container, and without it the tests skip with a stated reason so a contributor without Docker
  still gets a green suite. CI asserts they actually ran by reading the passed count, because
  `dotnet test` exits `0` for passed, for all-skipped and for zero matching tests alike -- the same
  reason `scan-vulnerable.sh` reads findings instead of a status.
- CI fails on dependencies with known advisories (`dotnet list package --vulnerable`, direct and
  transitive). The check reads the output rather than the exit code, which is `0` either way, and
  it also fails when the output is unrecognised -- otherwise a scan that did not run is
  indistinguishable from a clean one.
- CI generates a CycloneDX SBOM and classifies the third-party licenses in it. Two BOMs: the whole
  solution, uploaded as the artifact because an inventory is asked for complete, and the shipped
  library alone, which is the scope the license verdict is formed on -- a copyleft test framework
  is not redistributed by this package. Measured before it was built: CycloneDX does populate the
  `licenses` field for NuGet, 33 of 36 components resolving to an SPDX identifier, but presence is
  not knowledge -- the other three declare the legacy NuGet `licenseUrl` and arrive as
  `"Unknown - See URL"`, a populated field saying nothing. Those are reported as unknown rather
  than folded into permissive. The license verdict is advisory and says on every clean run what
  would have to hold for it to block; failing to reach a verdict at all -- no BOM, an empty or
  unparseable one, zero components, or a failed classifier self-test -- is a hard failure, because
  "I read nothing" must not be able to look like "nothing found".
- Tests now also run against a real SQL Server, the provider where the same model resolves
  `decimal` to `decimal(18,2)` and rounds. No consumer deploys on it, which is why it was the gap:
  the provider nobody runs is the provider nobody notices, and it is the one that silently changes
  an amount. Six tests pin the harness really reaching SQL Server, the schema, the one decimal
  comparison the library performs in SQL, optimistic concurrency, that all 13 mapped decimal
  columns resolve to `decimal(18,2)` -- read out of `INFORMATION_SCHEMA`, with the column count
  itself asserted so a new decimal property cannot go unchecked -- and that `11.3862` comes back as
  `11.39` where PostgreSQL returns it whole. Configured exactly like the PostgreSQL harness:
  `CASHIERMOLLIE_TEST_SQLSERVER`, no Testcontainers, skip with a stated reason when absent, and CI
  asserts the slice ran. The precision tests are expected to change when explicit precision is set
  on those columns; that is what they are for.

### Added
- **A coupon now changes the amount.** Given a code, both engines validate it and record the
  redemption when the subscription is created — an unknown code throws instead of being dropped —
  and the `Managed` engine subtracts the discount from every recurring charge until the coupon's
  cycles are spent. The cycle is consumed **only after** the discounted payment succeeded, so a
  failed charge no longer costs the customer one. A discount never produces a negative amount.
  Pinned by tests that assert the amount handed to Mollie: 29.00 with a 10% coupon charges 26.10,
  without one charges 29.00, and a quantity of three discounts 3.00 rather than 9.00 — both shipped
  handlers multiply by quantity themselves, so passing a gross amount would apply it twice.
  Verified by sabotage: removing the subtraction fails three of the ten coupon tests and leaves the
  known-negative passing; passing the gross instead of the unit price fails only the quantity test,
  which is the only one that can see it.
  On `MollieNative` the redemption is recorded and reduces nothing, because that engine makes no
  recurring charge at all — it logs a warning naming the code rather than staying silent.
- **`ICouponService` gained `CalculateActiveDiscountAsync` and `ConsumeRedemptionAsync`**, and both
  engines now take an `ICouponService<TKey>`. Required rather than optional: a nullable dependency
  would mean an engine that silently cannot apply a coupon, which is the defect being removed.
  Neither known consumer constructs an engine directly (measured: no reference to `IBillingEngine`
  in either), so the constructor change is inert for them.
- **Metadata reaches Mollie.** `WithMetadata()` on the subscription builder and on the charge builder
  now send their dictionary as JSON on the payment request; an absent or empty dictionary sends no
  metadata field rather than `{}`. Asserted on the request object handed to the Mollie client, which
  is the last point this library controls. **Not covered:** a run against Mollie's test mode — the
  credential for that is held in the secret store, and a simulated call would be worth less than the
  gap it hides. Scope: the **first** payment only; recurring charges come from order items, which
  have no metadata column.
- `CouponDiscount` and `CouponDiscountStatus`: a discount carries why it is what it is, so a
  redemption whose definition has been removed from configuration is distinguishable from no coupon
  at all. The first charges full price and logs a warning; collapsing them would charge full price in
  silence.

### Changed
- **The default engine's documentation no longer claims to delegate to Mollie's Subscription API.**
  Measured 2026-10-26: `MollieSubscriptionId` has no assignment anywhere in this library and
  `IMollieClientService.CreateSubscriptionAsync` has no caller, so `MollieNative` registers no
  recurring subscription with Mollie and nothing is charged after the mandate payment; the
  cancel-at-Mollie and update-at-Mollie branches are unreachable. Corrected in the engine's own
  summary, in the README's Billing Engines section, and in the dunning table, whose `MollieNative`
  row described Mollie retrying a subscription that is never created. The gap itself is now the
  top item in `BACKLOG.md`, with options rather than a chosen solution.
- **Proration now fails at every entry point, not just the documented two.** Both billing engines
  guard `CreateSubscriptionAsync` and `SwapPlanAsync`, so a caller who injects the public,
  DI-registered `IBillingEngine` no longer gets the old silence. Create is guarded as well as swap
  for the same reason `WithProration()` throws on the create path: the flag lives on
  `SubscriptionOptions`, and a caller who sets it believes proration is enabled for that
  subscription. The message and the condition now live in one place, called from five sites, so
  neither can drift. Measured before the change: neither known consumer calls an engine directly,
  so this completes the previous decision rather than taking a new one.
- **The coupon and metadata paths are documented as inert, in the package itself.** Measured
  2026-10-26: `SubscriptionOptions.CouponCode` and `SubscriptionOptions.Metadata` each have exactly
  one site in production code and it is the builder *writing* the value; nothing reads either.
  `WithCoupon()` therefore creates the subscription at full price with no redemption, no event and
  no error, `WithMetadata()` drops the dictionary (no request this library sends carries metadata),
  and `IChargeBuilder.WithMetadata` stores into a field nothing reads -- its previous summary said
  "for your own reference", and there was nowhere to refer to it from. `ICouponHandler.CalculateDiscount`
  has no call site either: it is a calculator the consumer invokes, so no coupon reduces any amount.
  All of this is now stated on the members, which ship in the package and so appear in IntelliSense.
  **Not changed:** these methods still accept and ignore their arguments. Making them throw, as
  `WithProration()` does, is a breaking change on a published API and therefore a decision, not a
  repair -- the same reason the swap and quantity no-ops are still accepted.
- `SwapOptions.Prorate` no longer documents the credit it stopped computing: the summary still read
  "calculates proration credit for unused time on the current plan" one commit after the property
  began to throw.

### Fixed
- **The options detector counted a write as a read, and had certified two silent no-ops for
  months.** `OptionsSurfaceTests` exists to catch settable options nothing honours; its scan matched
  every mention outside a comment, so the builder's `CouponCode = _coupon` -- a *write*, on its way
  to an engine that ignores the field -- passed as evidence that something read it. The pattern now
  requires an instance dot and rejects a following single `=`, keeping `==` and compound assignment
  as reads, and a new test pins the distinction against constructed input. Verified by sabotage:
  with the old pattern the suite stays green while `CouponCode` is undeclared, with the new one it
  fails -- same test, two patterns. The comment stripper earned its keep in the same change: the
  sentences added to say that these options are unread *mention both names with a dot*, and without
  stripping they would have credited them as read.
- The coupon documentation in the README did not match the code in three ways: the example called
  `ValidateAsync`/`RedeemAsync` with the wrong arity and argument order, the `Coupons` configuration
  was shown as a JSON array when the reader treats it as an object keyed by coupon code, and the
  documented fields (`Type`, `Value`, `MaxRedemptions`) are read nowhere -- the reader looks for
  `HandlerType`, `Times` and `Context`. The example as published could not compile and the
  configuration as published could not load.
- `ConfigCouponRepository` no longer uses `?? "percentage"` on a configuration key. `IConfiguration`
  returns an empty string for a key that is present and empty, so the coalesce never fired and the
  handler lookup then threw on `""`; an empty value is now treated as a missing one.

- **Breaking: `WithProration()` and a swap with `SwapOptions { Prorate = true }` now throw
  `NotSupportedException` instead of being accepted and silently ignored.** Measured 2026-10-04:
  `Prorate` had five write sites and **zero** read sites -- neither billing engine ever looked at
  it -- while the XML doc on `SwapOptions.Prorate` stated it "calculates proration credit for
  unused time on the current plan". A caller therefore received no credit and no error, which is
  the one state indistinguishable from a working implementation. Proration itself is still not
  implemented; this change only stops the library from claiming otherwise.
  **Closed since:** the engines guard it too -- see "proration now fails at every entry point"
  below. The guards no longer sit only at the documented consumer entry points.
  **Before proration is built,** the 13 `decimal` columns need an explicit precision: without
  `HasPrecision` they resolve per provider -- `numeric` on PostgreSQL (exact), `TEXT` on SQLite,
  `decimal(18,2)` on SQL Server. Proration produces fractional cents, so the same code would
  otherwise yield different money on different providers.
- Restores are now locked: `RestorePackagesWithLockFile` is enabled and `packages.lock.json` is
  committed for both projects. Restores resolve to recorded versions rather than to whatever is
  newest, and a dependency scan has an exact transitive list to work from instead of producing an
  empty result against a green build. Contributors: a deliberate dependency change now also updates
  the lock file, and `dotnet restore --locked-mode` verifies it.

### Deprecated
- `CashierMollieOptions.OrderNumberFormat` is slated for removal in the next major version. It was
  never read: no code in this library builds an order number at all, so a value here has never done
  anything. The removal waits for a major because the property is published API, and until then its
  documentation says so rather than describing an effect. Recorded here rather than in a comment
  because a major version bump is decided while reading this file -- a "remove it later" note
  elsewhere is a condition with nothing to make anyone read it.

## [0.4.0] - 2026-07-27

Driven by the first real integration of this library into an application. Every item below is
something the published documentation got wrong or failed to convey, found because the integration
verified the docs against the source instead of taking them on trust.

### Added
- `CashierStartupDiagnostics` -- logs the effective billing engine at startup, and warns when the
  webhook URL handed to Mollie is not an absolute `http(s)` URL. Both failure modes were previously
  silent until real payments ran. Distinguishes an *unset* `WebhookUrl` (falls back to the relative
  `WebhookPath`) from a *set but unusable* one, because the fix differs.
- Tests covering the new diagnostics, including a regression test for the `file://` case below.
- `global.json` pinning the SDK, with `rollForward: latestPatch`. The CI workflow now installs from
  it (`global-json-file`) instead of carrying its own version, so the SDK is stated once.

### Fixed
- **Build, `main` was red:** `CashierStartupDiagnostics` passed `BillingEngine.ToString()` to a
  `LoggerMessage` method. Arguments are evaluated at the call site even when the level is disabled,
  which CA1873 flags; with repo-wide `TreatWarningsAsErrors` that is a build error. The enum is now
  passed directly and formatted lazily inside the generated method.
- **Build reproducibility:** the workflow requested SDK `10.0.x` and the repo had no `global.json`,
  so the runner resolved whatever was newest. Combined with `AnalysisLevel: latest-recommended` --
  itself "whatever the newest SDK recommends" -- a newly shipped analyzer rule could turn `main` red
  with no code change, which is exactly how CA1873 arrived. Two floating references, one pin fixes
  both: the analyzer set is now a property of the pinned SDK rather than of the calendar.
- **Docs, security-relevant:** the webhook trust invariant (Mollie does not sign webhooks; safety
  depends on never trusting the request body) existed only as a one-line footnote at the end of the
  Webhooks section. Our first consumer read the README and still had to derive the property from
  the source. Promoted to a dedicated Security section stating the invariant and the concrete
  failure mode, mirrored as XML docs on `UseCashierWebhook` and `IWebhookService.HandlePaymentAsync`.
- **Docs:** README claimed the middleware matches `WebhookUrl`; it matches `WebhookPath`. The config
  example omitted `WebhookPath` entirely, and the configuration reference listed `WebhookUrl` with
  the wrong default (`"/cashier/webhook"` instead of empty) while omitting `WebhookPath`. Following
  the README could leave Mollie calling a path the application does not serve.
- **Docs:** the quickstart called `AddMollieApi` without showing its `using`. It lives in
  `Mollie.Api`, not `Mollie.Api.Extensions` -- our first consumer had to decompile to find it.
- **Docs:** retry ownership was undocumented and inferred incorrectly as "the library handles it".
  It does not: there is no dunning logic at all. Now documented per engine.
- **Docs:** `Subscription.Name` (the subscription *slot*) vs `Plan` (the priced plan) had no stated
  semantics, so consumers invented their own.

### Known issues
- `OrderPaymentFailedDueToInvalidMandate<TKey>` is declared and unit-tested but never dispatched by
  any code path. Flagged in the README; do not build on it.

## [0.3.0] - 2026-03-06

### Added
- `IHasTimestamps` and `IHasConcurrencyToken` interfaces for type-safe automatic timestamp/concurrency handling in `SaveChangesAsync`
- `UpdateCustomerAsync` on `IMollieClientService` — update customer name/email at Mollie
- Exception logging in `ManagedBillingEngine.ProcessDueItemsAsync` catch block
- 283 tests (was 281)

### Fixed
- **Critical:** Webhook idempotency guard silently dropped chargebacks — Mollie sends chargebacks with status still "paid", so the `status == status` early return prevented chargeback detection
- `CashierService.UpdateMollieCustomerAsync` now actually updates the customer at Mollie (was read-only stub)
- `CreditService.ApplyCreditAsync` concurrency retry now reloads only conflicting entities via `ex.Entries` instead of all tracked entities

### Changed
- All models with `UpdatedAt`/`RowVersion` now implement `IHasTimestamps`/`IHasConcurrencyToken` (Subscription, Payment, OrderItem, Order, Credit, Refund)
- `SaveChangesAsync` override uses interface casts instead of string-based property lookup — faster and compile-time safe
- Removed 16 redundant `UpdatedAt` assignments across services (handled automatically by `SaveChangesAsync`)

## [0.2.0] - 2026-03-04

### Added
- Dual billing engine (Strategy Pattern): `MollieBillingEngine` (Mollie native) and `ManagedBillingEngine` (local billing cycle)
- `CashierBackgroundService` for timer-based processing of due OrderItems (Managed engine)
- One-off charges via `IChargeBuilder` (with or without existing mandate)
- Coupon system: `ICouponRepository`, `ICouponHandler`, `CouponService` with fixed/percentage discount handlers
- Credit/balance system: per-owner, per-currency credits with add/apply/check
- Refund system: partial and complete refunds via Mollie API with local tracking
- Chargeback detection via webhook (`AmountChargedBack`)
- Payment method update flow (mandate renewal)
- Mandate validation and revocation
- Quantity management (update, increment, decrement) on subscriptions
- Invoice interface (`IInvoiceGenerator<TKey>`) with `NullInvoiceGenerator` default
- 23 domain events via `ICashierEventDispatcher`
- Webhook middleware (`UseCashierWebhook()`) with idempotency, payment ID validation, and error differentiation
- 281 tests (unit + integration + end-to-end)
- Input validation across all services (guard clauses, amount ceilings)
- Source-generated logging (`[LoggerMessage]`) for CA1848 compliance
- Concurrency retry for credit balance operations (`DbUpdateConcurrencyException`)

### Changed
- `NullCashierEventDispatcher` registered as Singleton (was Scoped)
- `SubscriptionOptions` converted to record type
- `Subscription.Quantity` changed from `decimal?` to `int?`
- Webhook middleware returns HTTP 500 on infrastructure errors (was 200), HTTP 200 on business logic errors

## [0.1.0] - 2026-03-03

### Added
- Initial project scaffold
- `Subscription`, `Payment`, `OrderItem`, `Order` models
- `CashierDbContext` with EF Core configuration
- `IBillable` interface for owner entities
- `ICashierService` with subscription CRUD (create, cancel, resume, swap)
- `ISubscriptionBuilder` fluent API for subscription creation
- `MollieClientService` wrapping Mollie.Api
- Basic webhook handling
- DI registration via `AddCashierMollie<TKey>()`
- Grace period and trial support
- MIT License
