# Refunds that survive a crash

Status: decided 2026-12-31. Tested against a mocked Mollie only.

## Problem

`RefundAsync` books the amount, asks Mollie, then saves the `Refund` row. A process that dies in
between leaves an amount booked with no record, and nobody can tell whether Mollie paid. A caller
who repeats the call pays twice.

## What Mollie offers (documentation, read 2026-12-31)

- `Idempotency-Key` on every POST, kept for one hour. Same key at the same time: 409.
- A refund takes `metadata` and returns it.
- `GET /v2/payments/{id}/refunds` lists the refunds of a payment, paged. The documentation does not
  say whether failed or canceled ones are included.

Not documented, to measure in test mode: does `amountRefunded` include a queued or pending refund.

## Decision

A request row is written before Mollie is asked (new table `cashier_refund_requests`, the existing
tables are unchanged). It is written in one save with the booking on the payment, and, for an early
end or an upgrade, in one save with the end of the subscription, so no crash can end a subscription
and forget what is owed.

The row carries a `Reference`. Mollie gets it as `metadata.cashier_refund` and inside the
idempotency key `cashier-refund-{Reference}`.

Callers name each refund with an idempotency key, as they do for charges. Repeating a key returns
the same refund; a key with another payment amount or description is refused. Keys starting with
`cashier:` belong to the library.

### Resuming a request

1. Search the payment's refunds for the reference. Found: record it. Nothing is sent.
2. Not found and the last attempt is younger than five minutes: it may still be in flight. Wait.
3. Not found, and Mollie's `amountRefunded` plus every open amount of this payment that Mollie does
   not list is more than what is booked: something was refunded that cannot be told apart from this
   request. Do not send; report.
4. A request that was claimed is never sent again. Only one never claimed is claimed (`RowVersion`)
   and sent. A sender frozen for more than the idempotency hour would otherwise pay twice after
   another instance had resent. The claim is released only when the attempt certainly changed
   nothing: held up before the call, 401/403/429, or no connection.

A refusal removes the request and takes the booking back. 401, 403 and 429 are not refusals.

After 24 hours nothing is sent any more; the library keeps looking and raises `RefundUnresolved`
once. A refund found as `failed` or `canceled` is recorded, its booking released and `RefundFailed`
raised.

### Who resumes

The caller, by repeating the call with the same key, and `RefundRecoveryBackgroundService` (on by
default). The job is needed because nobody repeats the refunds of an early end or an upgrade.

### Parallel instances

The unique index on `(PaymentId, KeyHash)` lets one of two equal calls create the request. The
`RowVersion` claim lets one instance resend. The unique `MollieRefundId` lets one record the result.

A request reported as unresolved is never sent. A request older than a minute that was never
sent is looked up before it is sent. A refusal the recovery job gets raises `RefundFailed`, as no caller
receives it. If an early end cannot be saved, the end is taken off the context again; an upgrade
keeps its requests tracked, because its charge is already made.

## Giving up and later failures (2026-12-31)

`DiscardPendingAsync` is for a person, and only for a reported request. The row stays with
`DiscardedAt`, so the same key cannot pay later; a send that arrives afterwards is booked again.

Recorded refunds in `queued`, `pending` or `processing` are asked for by id. `Refund.Status` is a
concurrency token, so only one instance releases the booking of a failed one. Only refunds with a
request row are checked: older rows may have been corrected by hand.

The webhook reads Mollie again after the local payment when the payment has requests: an answer from
before a release, set against a payment from after it, would look like a refund made elsewhere. A
discarded request that was paid is booked up to what Mollie lists, not added to the stored amount,
which the webhook may already have raised.

## Rejected

- Resending after an unknown outcome, even with the metadata lookup first: the lookup says nothing
  about a request still held by another process.
- Columns on `cashier_refunds` instead of a new table: `MollieRefundId` is required and unique there,
  and every reader of the table would have to skip half-made rows.
- Relying on the idempotency key alone: it expires after an hour.
- Taking the booking back after an unknown outcome when Mollie shows no refund: a request still on
  its way can land afterwards.

## Remaining risk

- A refund lost before or during the send needs a person. That is the price of sending once.
- A person discards a request that is still under way and refunds again.
- A retry policy on the Mollie client repeats the call within one send.
- A database restored to before a claim: Mollie is listed before any later send.
