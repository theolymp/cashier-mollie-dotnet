# Subscriptions Mollie stops by itself (2026-12-31)

Status: decided, built behind `CashierMollie:SubscriptionSync:Enabled` (off by default). Not run
against Mollie's test mode.

## Facts from Mollie's documentation

- The payment webhook is called for payment statuses, refunds and chargebacks. No webhook is
  documented for a subscription's status or a revoked mandate
  (https://docs.mollie.com/reference/webhooks).
- A subscription is `pending`, `active`, `canceled`, `suspended` or `completed`, and the status
  "is directly related to the status of the underlying customer or mandate"
  (https://docs.mollie.com/reference/get-subscription). When exactly Mollie suspends is not described.

## Decision

A job asks Mollie for each active or paused subscription, once a day by default.

| Mollie | Local result |
|---|---|
| `canceled`, `completed` | `cancelled`, ends with the paid cycle |
| `suspended` | `paused`: no access, reversible |
| `active`, local `paused` | `active` again |
| anything else, or the lookup fails | unchanged |

## Rejected

- **Check on each payment webhook only:** a stopped subscription produces no payment.
- **Cancel a suspended one:** not reversible here. `UpdatePaymentMethodAsync` stores no payment, so a
  resume would use the old mandate, and the unique name blocks a new subscription.
- **Only report `suspended`:** the local status would stay `active`, and a handler that ignores the
  event leaves access without payment.
- **On by default:** one API call per subscription and pass, and new status changes on upgrade.

## Consequences

`paused`, so far unused, is now set by the library. `past_due` rows are left to dunning.
