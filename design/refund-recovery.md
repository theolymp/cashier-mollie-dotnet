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
4. Otherwise claim the row (`RowVersion`) and send again with the same key and metadata. This is
   safe after the idempotency hour too, because step 1 has just shown that Mollie has no refund with
   this reference.

Only a refusal of the first send removes the request and takes the booking back. A refusal of a
repeat proves nothing (the first attempt may be the reason), so the request stays open. 401, 403
and 429 are not refusals.

After 24 hours nothing is sent any more; the library keeps looking and raises `RefundUnresolved`
once. A refund found as `failed` or `canceled` is recorded, its booking released and `RefundFailed`
raised.

### Who resumes

The caller, by repeating the call with the same key, and `RefundRecoveryBackgroundService` (on by
default). The job is needed because nobody repeats the refunds of an early end or an upgrade.

### Parallel instances

The unique index on `(PaymentId, KeyHash)` lets one of two equal calls create the request. The
`RowVersion` claim lets one instance resend. The unique `MollieRefundId` lets one record the result.

A request reported as unresolved is never sent again. A request older than a minute that was never
sent is checked like a sent one. A refusal the recovery job gets raises `RefundFailed`, as no caller
receives it. If an early end cannot be saved, the end is taken off the context again; an upgrade
keeps its requests tracked, because its charge is already made.

## Rejected

- Columns on `cashier_refunds` instead of a new table: `MollieRefundId` is required and unique there,
  and every reader of the table would have to skip half-made rows.
- Relying on the idempotency key alone: it expires after an hour.
- Taking the booking back after an unknown outcome when Mollie shows no refund: a request still on
  its way can land afterwards.

## Remaining risk

A process frozen for more than an hour between the send check and the HTTP request, after another
instance has resent. This cannot be closed locally.
