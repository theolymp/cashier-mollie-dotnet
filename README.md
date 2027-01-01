<p align="center">
  <img src="https://www.mollie.com/assets/images/branding/mollie-logo.svg" alt="Mollie" width="200">
</p>

<h1 align="center">CashierMollie for .NET</h1>

<p align="center">
  <strong>Mollie subscription management for ASP.NET Core</strong><br>
  A .NET port of the excellent <a href="https://github.com/mollie/laravel-cashier-mollie">mollie/laravel-cashier-mollie</a> package.
</p>

<p align="center">
  <a href="https://www.nuget.org/packages/CashierMollie"><img src="https://img.shields.io/nuget/v/CashierMollie.svg" alt="NuGet"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-blue.svg" alt="License"></a>
  <img src="https://img.shields.io/badge/.NET-10.0-purple.svg" alt=".NET 10">
  <img src="https://img.shields.io/badge/.NET-11.0-purple.svg" alt=".NET 11">
</p>

---

CashierMollie provides a fluent, expressive API for managing [Mollie](https://www.mollie.com) recurring payments and subscriptions in ASP.NET Core applications. It handles the complexities of subscription billing so you can focus on your product.

> **Acknowledgement:** This project is heavily inspired by and aims for feature parity with the outstanding [laravel-cashier-mollie](https://github.com/mollie/laravel-cashier-mollie) package, originally created by [Sander van Hooft](https://github.com/sandervanhooft) and maintained by the Laravel/Mollie community. Their thoughtful API design and thorough approach to subscription billing formed the blueprint for this .NET implementation. Thank you for paving the way!

## Table of Contents

- [Features](#features)
- [Requirements](#requirements)
- [Installation](#installation)
  - [Type name collisions](#type-name-collisions)
- [Configuration](#configuration)
- [Getting Started](#getting-started)
  - [Implement IBillable](#1-implement-ibillable-on-your-user-model)
  - [Register Services](#2-register-services)
  - [Database Setup](#3-database-setup)
- [Subscriptions](#subscriptions)
  - [Creating Subscriptions](#creating-subscriptions)
  - [Checking Subscription Status](#checking-subscription-status)
  - [Cancelling Subscriptions](#cancelling-subscriptions)
  - [Resuming Subscriptions](#resuming-subscriptions)
  - [Swapping Plans](#swapping-plans)
  - [Trial Periods](#trial-periods)
  - [Grace Periods](#grace-periods)
  - [Multiple Subscriptions](#multiple-subscriptions)
  - [Quantity Management](#quantity-management)
- [Billing Engines](#billing-engines)
- [Coupons](#coupons)
- [Credits](#credits)
- [One-off Charges](#one-off-charges)
- [Refunds](#refunds)
- [Payment Method Update](#payment-method-update)
- [First Payment & Mandates](#first-payment--mandates)
- [**Security**](#security) -- **webhook trust invariant, read before writing a custom handler**
- [Webhooks](#webhooks)
  - [Middleware (Recommended)](#webhook-middleware-recommended)
  - [Manual Handling](#manual-webhook-handling)
- [Events](#events)
  - [Available Events](#available-events)
  - [Handling Events](#handling-events)
- [Database Schema](#database-schema)
- [API Reference](#api-reference)
  - [ICashierService](#icashierservicetkey)
  - [ISubscriptionBuilder](#isubscriptionbuildertkey)
  - [Subscription Model](#subscriptiontkey-model)
- [Configuration Reference](#configuration-reference)
- [Roadmap](#roadmap)
- [Testing your integration](#testing-your-integration)
- [Contributing](#contributing)
- [Credits](#credits)
- [License](#license)

## Features

- **Subscription lifecycle** -- create, cancel, resume, and swap subscriptions with a fluent API
- **Dual billing engine** -- `MollieNative` (default), where Mollie charges a priced subscription every calendar month, with upgrades credited pro rata and downgrades at the end of the paid cycle; or a self-managed billing cycle (`Managed`) with background processing -- see [Billing Engines](#billing-engines)
- **First payment flow** -- automatic mandate creation via Mollie checkout or direct mandate-based activation
- **Proration of a swap: rejected, by decision.** `WithProration()` and `SwapOptions { Prorate = true }` throw `NotSupportedException` on both engines; they stay in the API only so that code relying on them fails loudly instead of being charged the full price in silence. A swap takes effect at the next cycle. The one pro-rata credit this library computes is the upgrade's: `UpgradeAsync` (`MollieNative`) credits the unused days of the subscriptions it replaces
- **Trial periods** -- built-in support for trial days
- **Grace periods** -- cancelled subscriptions remain active until the billing period ends
- **Quantity management** -- update, increment, and decrement `Subscription.Quantity`. ⚠️ **Not seat-based billing**: no billing path reads that field, so changing it does not change what is charged
- **Coupon system** -- fixed and percentage-based discounts with pluggable `ICouponRepository` and `ICouponHandler`. Only the `Managed` engine applies a discount to its charges; `MollieNative` records the coupon and charges the full price -- see [Coupons](#coupons)
- **Credit / balance system** -- add, apply, and check account credit balances per currency
- **One-off charges** -- fluent `IChargeBuilder` for single payments with or without mandate
- **Refund system** -- partial and complete refunds via Mollie with local tracking
- **Payment method update** -- initiate payment method changes via first payment flow
- **Mandate management** -- check mandate validity and revoke mandates
- **Chargeback detection** -- automatic tracking and events for chargebacks
- **Invoices** -- not built. Create them in your `OrderPaymentPaid<TKey>` handler.
- **Webhook handling** -- opt-in middleware for automatic processing of Mollie payment notifications
- **Event system** -- 30 domain events via pluggable `ICashierEventDispatcher`
- **EF Core integration** -- 10 entities across 10 tables with a single `ModelBuilder` extension
- **Generic owner key** -- supports `string`, `int`, `Guid`, or any `IEquatable<TKey>` type for your user model
- **Dependency injection** -- first-class ASP.NET Core DI support with a single `AddCashierMollie<TKey>()` call

## Requirements

- [.NET 10](https://dotnet.microsoft.com/download) or later. The package ships builds for net10.0 and net11.0
- [Entity Framework Core 10](https://www.nuget.org/packages/Microsoft.EntityFrameworkCore)
- [Mollie.Api 5.1.1+](https://www.nuget.org/packages/Mollie.Api)
- A [Mollie account](https://www.mollie.com/signup) with recurring payments enabled

## Installation

```bash
dotnet add package CashierMollie
dotnet add package Mollie.Api
```

CashierMollie wraps Mollie.Api but does not bundle it -- you register the Mollie API clients yourself, giving you full control over Mollie configuration.

### Upgrading to Mollie.Api 5

This version needs Mollie.Api 5. CashierMollie's own interfaces keep their signatures, and no
database migration is needed. What can break in your code comes from Mollie.Api, see its
[migration guide](https://github.com/Viincenttt/MollieApi):

- Mollie.Api's clients (`IPaymentClient` and the others) return `MollieResult<T>` and no longer throw
  when Mollie refuses a call. If you call them yourself, call `.EnsureSuccess()`.
- If you implement or decorate `IMollieClientService`, keep throwing `MollieApiException` for a
  refused call. The billing engines decide from it whether a charge may be repeated.
- `Amount.Value` is a `decimal`, timestamps are `DateTimeOffset`, calendar dates such as
  `StartDate` and `NextPaymentDate` are `DateOnly?`. This also applies to what `FakeMollieClient`
  returns.
- Mollie.Api no longer rounds an `Amount`. If you build one yourself, round it first.
- Code that constructs Mollie.Api response types, for example in tests, has new `required` members
  to set.
- If you set `MollieOptions.RetryPolicy`: it is now a Polly 8 pipeline, and the built-in policy
  waits differently between attempts. The Polly 7 packages are no longer pulled in.

### Type name collisions

A billing library models the same concepts your application does, so a few type names are likely to
clash with your own. Most of ours do not, because the entity types are **generic** -- your
non-generic `Subscription` and our `Subscription<TKey>` differ in arity and coexist happily. The
ones that can genuinely collide are the non-generic types:

| Ours | Clashes with a typical |
|------|------------------------|
| `SubscriptionStatus` (static class of `const string`) | `SubscriptionStatus` enum |
| `Coupon` | `Coupon` entity |
| `SubscriptionOptions` | `SubscriptionOptions` DTO |

If both names are in scope in the same file, the compiler reports `CS0104` and you alias one:

```csharp
using CashierStatus = CashierMollie.Models.SubscriptionStatus;
```

Note that `SubscriptionStatus` holds **`string` constants**, not enum members -- `Status` is a
`string` column. If your own `SubscriptionStatus` is an enum, assigning one to the other does not
compile, so this particular clash surfaces immediately rather than silently.

## Configuration

Add a `CashierMollie` section to your `appsettings.json`:

```json
{
  "CashierMollie": {
    "ApiKey": "test_xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
    "Currency": "EUR",
    "WebhookPath": "/cashier/webhook",
    "WebhookUrl": "https://yourdomain.com/cashier/webhook",
    "FirstPaymentRedirectUrl": "https://yourdomain.com/billing/return"
  }
}
```

> **⚠️ `WebhookPath` and `WebhookUrl` are two different settings and you need both.**
> `WebhookPath` is the **local path the middleware listens on**. `WebhookUrl` is the **absolute URL
> handed to Mollie** so it knows where to call you. **Their path components must match**, or Mollie
> will call a path your application does not serve.
>
> If you leave `WebhookUrl` empty it falls back to `WebhookPath` -- which is a *relative* path, and
> **Mollie requires an absolute HTTPS URL**. That combination fails only once real payments start,
> so set `WebhookUrl` explicitly. The library logs a warning at startup when the effective URL is
> not absolute (since 0.4.0).

> **Important:** For production, use `live_xxx` API keys. The `WebhookUrl` must be a publicly accessible HTTPS URL. For local development, use a tunnel service like [ngrok](https://ngrok.com) or [Cloudflare Tunnel](https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/).

## Getting Started

A runnable example lives in [`samples/CashierMollie.Sample`](samples/CashierMollie.Sample): a minimal
API selling three plans on `MollieNative`, with upgrade, downgrade, cancellation, termination with
refund and payment default. It also contains the scripted run against Mollie's test mode
([`TESTMODE.md`](samples/CashierMollie.Sample/TESTMODE.md)).

### 1. Implement IBillable on your user model

```csharp
using CashierMollie.Interfaces;
using Microsoft.AspNetCore.Identity;

public class AppUser : IdentityUser, IBillable<string>
{
    // These are required by IBillable<TKey>:
    // string Id           -- inherited from IdentityUser
    // string? Email       -- inherited from IdentityUser
    // string? Name        -- you may need to add this

    public string? MollieCustomerId { get; set; }
    public string? MollieMandateId { get; set; }
    public string? Name { get; set; }
}
```

`IBillable<TKey>` works with any key type. For example, with `int` keys:

```csharp
public class AppUser : IBillable<int>
{
    public int Id { get; set; }
    public string? MollieCustomerId { get; set; }
    public string? MollieMandateId { get; set; }
    public string? Email { get; set; }
    public string? Name { get; set; }
}
```

### 2. Register services

In your `Program.cs`:

```csharp
using CashierMollie.Extensions; // AddCashierMollie, UseCashierWebhook
using Mollie.Api;               // AddMollieApi  <-- NOT Mollie.Api.Extensions

var builder = WebApplication.CreateBuilder(args);

// Register Mollie API clients (from the Mollie.Api package)
builder.Services.AddMollieApi(options =>
{
    options.ApiKey = builder.Configuration["CashierMollie:ApiKey"];
});

// Register CashierMollie services
builder.Services.AddCashierMollie<string>(builder.Configuration);

var app = builder.Build();

// Enable automatic webhook handling (optional -- see Webhooks section)
app.UseCashierWebhook();

app.Run();
```

> **Watch the namespaces -- they differ, and the wrong guess fails to compile with no hint where to look.**
> `AddCashierMollie` and `UseCashierWebhook` live in `CashierMollie.Extensions`, but `AddMollieApi`
> lives in **`Mollie.Api`** -- *not* in `Mollie.Api.Extensions`, which exists but holds only internal
> helpers. You write these two registration calls in one breath, so it is natural to assume one
> `using` covers both. Our first production consumer had to decompile the package to find this.

### 3. Database setup

CashierMollie uses Entity Framework Core for data persistence. Apply the schema to your existing `DbContext`:

```csharp
using CashierMollie.Data;

public class AppDbContext : DbContext
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Adds all 10 CashierMollie tables: cashier_subscriptions, cashier_order_items,
        // cashier_payments, cashier_orders, cashier_credits, cashier_refunds,
        // cashier_redeemed_coupons, cashier_charges, cashier_outbox_events,
        // cashier_refund_requests
        modelBuilder.ApplyCashierMollie<string>();
    }
}
```

Then generate and apply migrations:

```bash
dotnet ef migrations add AddCashierMollieTables
dotnet ef database update
```

> **Note:** You can also provide a separate `DbContext` for CashierMollie via the `dbContextOptions` parameter in `AddCashierMollie<TKey>()` if you prefer to keep billing tables in a separate database.

## Subscriptions

### Creating subscriptions

Inject `ICashierService<TKey>` and use the fluent subscription builder:

```csharp
public class BillingController : Controller
{
    private readonly ICashierService<string> _cashier;

    public BillingController(ICashierService<string> cashier)
    {
        _cashier = cashier;
    }

    public async Task<IActionResult> Subscribe(AppUser user)
    {
        var result = await _cashier.NewSubscription(user, "default", "pro-monthly")
            .CreateAsync();

        if (result.RequiresAction)
        {
            // User needs to complete the first payment via Mollie checkout
            return Redirect(result.CheckoutUrl!);
        }

        // Subscription is active immediately (user already has a mandate)
        return RedirectToAction("Dashboard");
    }
}
```

The three arguments to `NewSubscription` are:

| Parameter | Description |
|-----------|-------------|
| `owner` | Your user model implementing `IBillable<TKey>` |
| `name` | A label for this subscription (e.g. `"default"`, `"extra"`) -- used to distinguish multiple subscriptions per user |
| `plan` | The plan identifier matching your Mollie configuration |

### Checking subscription status

```csharp
// Is the user subscribed to the "default" subscription?
bool isSubscribed = await _cashier.IsSubscribedAsync(user, "default");

// Is the subscription on a trial period?
bool onTrial = await _cashier.OnTrialAsync(user, "default");

// Is the subscription cancelled but still within the grace period?
bool onGracePeriod = await _cashier.OnGracePeriodAsync(user, "default");
bool isCancelled = await _cashier.IsCancelledAsync(user, "default");

// Get the full subscription object for detailed inspection
var subscription = await _cashier.GetSubscriptionAsync(user, "default");

if (subscription != null)
{
    bool isActive    = subscription.IsActive();
    bool isCancelled = subscription.IsCancelled();
    bool isEnded     = subscription.IsEnded();
    bool onTrial     = subscription.OnTrial();
}

// Get all subscriptions for a user
var allSubs = await _cashier.GetSubscriptionsAsync(user);
```

### Cancelling subscriptions

```csharp
// Cancel at end of billing period (grace period)
await _cashier.CancelAsync(user, "default");
```

When cancelled, the subscription enters a **grace period**. The user retains access until the current billing period ends. During this time:

- `IsSubscribedAsync()` returns `true`
- `OnGracePeriodAsync()` returns `true`
- `subscription.IsCancelled()` returns `true`

To cancel immediately without a grace period:

```csharp
await _cashier.CancelImmediatelyAsync(user, "default");
```

### Cancelling before the first payment

A `Pending` subscription ends at once, without a grace period or trial, and an ended subscription
cannot be resumed. The Mollie checkout stays open: if it is paid, no subscription starts and
`FirstPaymentPaidAfterCancellation<TKey>` is dispatched, so that you can refund it.

### Subscriptions Mollie stops by itself

Mollie has no webhook for a subscription it cancels or suspends, for example after a mandate was
revoked. On `MollieNative`, set `CashierMollie:SubscriptionSync:Enabled` to compare every active
subscription with Mollie once a day (one API call each). `canceled` and `completed` cancel it
locally at the end of the paid cycle. `suspended` sets it to `paused` (no access) until Mollie
reports it active again, or to `past_due` if a charge failed meanwhile. A paused subscription can be
cancelled. The library sets `paused` only
here, so do not set it yourself while the sync runs. Without the sync the local status stays as it
is. A renewal that was still being collected when Mollie stopped the subscription does not extend
the end date.

### Resuming subscriptions

A subscription can be resumed during its grace period:

```csharp
await _cashier.ResumeAsync(user, "default");
```

After resuming, the subscription is active again and `OnGracePeriodAsync()` returns `false`. Once the grace period has expired (`IsEnded()` returns `true`), a new subscription must be created.

### Swapping plans

> **`MollieNative`:** the new plan's price is resolved and sent to Mollie at once. Mollie charges
> at the start of a cycle, so the new amount is the next charge: a swap takes effect at the end of
> the paid cycle, without a refund, and `Plan` becomes the new plan when that charge is paid
> (`NextPlan` until then). That is a downgrade. An immediate change with credit is an
> [upgrade](#upgrading-with-credit). A subscription created before 0.6.0 has no price and a swap
> still changes only its label.
>
> **`Managed`** advances the plan at the next cycle. Give the new price with
> `new SwapOptions { UnitPrice = 9.99m }`: a swap to another plan without it throws `CashierException`,
> also when both plans cost the same. `Managed` never prorates, and `SwapOptions.Prorate` throws on both engines.

```csharp
// Swap to a different plan
var updated = await _cashier.SwapAsync(user, "default", "team-monthly");
```

### Upgrading with credit

`UpgradeAsync` replaces one or more subscriptions with a new one **now** (`MollieNative` only):

```csharp
var result = await _cashier.UpgradeAsync(user, "team", "team", replaces: [proSubscription]);
// result.Replaced          one line per replaced subscription: remaining days, value, refund
// result.CreditAppliedNet  the credit, a line of its own on the invoice
// result.ChargedNet / ChargedGross / Payment   what was charged now
```

- **Value of what is replaced:** `net x remaining whole days / days of the running cycle` (28 to 31
  for a month), rounded to the cent half
  away from zero, the current day counting as used. `net` is what the running cycle was worth.
- **Offset:** the summed value is credited, net, against the new plan's net price; the rest is
  taxed once and charged from the owner's mandate. A credit **larger** than the price is not held:
  the surplus is refunded onto the payments behind the replaced subscriptions, at the tax rate each
  was charged at.
- `new UpgradeOptions { OffsetCredit = false }` refunds the whole value and charges the full price.
  Use it when the owner's tax treatment changed since the old payments, so nothing is netted across
  two treatments.
- The replaced subscriptions end now, at Mollie as well. The new one is active at once, starts a
  fresh cycle today, and Mollie charges its full price from one cycle later.
- **Which** subscriptions an upgrade replaces is yours to decide: the library knows plan ids, not
  what a plan contains. The charge is the first call to Mollie, so a refused mandate leaves
  everything as it was.
- **Names are unique per owner over every row**, ended ones included: give the new subscription a
  name the owner has never used (for example the unit plus a date). Checked before the charge.
- **After the charge nothing is thrown.** A Mollie step that fails afterwards is logged and listed
  in `result.Incomplete`; the registration is retried by the payment's webhook or by
  `RepriceAsync`.
- `SubscriptionUpgraded<TKey>` carries the same result for an invoice handler.

### Trial periods

```csharp
var result = await _cashier.NewSubscription(user, "default", "pro-monthly")
    .TrialDays(14)
    .CreateAsync();

// Check trial status
bool onTrial = await _cashier.OnTrialAsync(user, "default");
```

During the trial period, the user is considered subscribed (`IsSubscribedAsync()` returns `true`).

### Grace periods

When a subscription is cancelled, it enters a grace period until the end of the current billing cycle. During this time the user still has access to the subscribed features.

```csharp
await _cashier.CancelAsync(user, "default");

// Still has access
bool subscribed = await _cashier.IsSubscribedAsync(user, "default");   // true
bool onGrace    = await _cashier.OnGracePeriodAsync(user, "default");  // true

// Can resume during grace period
await _cashier.ResumeAsync(user, "default");
```

### Multiple subscriptions

A single user can hold multiple subscriptions, each identified by a unique name:

```csharp
// Primary subscription
await _cashier.NewSubscription(user, "default", "pro-monthly").CreateAsync();

// Add-on subscription
await _cashier.NewSubscription(user, "addons", "extra-storage").CreateAsync();

// Check independently
bool hasPro    = await _cashier.IsSubscribedAsync(user, "default");
bool hasAddons = await _cashier.IsSubscribedAsync(user, "addons");

// Cancel only the add-on
await _cashier.CancelAsync(user, "addons");
```

### Quantity management

> ⚠️ **Changing the quantity does not change what is charged.** `Subscription.Quantity` is read only
> to compute increments and to report the previous value in the event. On `MollieNative` nothing is
> sent to Mollie at all, which keeps charging its constant amount. On `Managed` the charge is
> `OrderItem.UnitPrice * OrderItem.Quantity`, and the next item copies the **previous item's**
> quantity — so a seat change never reaches a charge. To bill a new seat count, set `Quantity` on the
> pending `OrderItem` (Managed), or update the Mollie subscription amount yourself (MollieNative).


Update subscription quantities for seat-based billing:

```csharp
// Set quantity to 10
await _cashier.UpdateQuantityAsync(user, "default", 10);

// Add 3 seats
await _cashier.IncrementQuantityAsync(user, "default", 3);

// Remove 2 seats (minimum 1)
await _cashier.DecrementQuantityAsync(user, "default", 2);
```

## Billing Engines

CashierMollie supports two billing strategies via the `IBillingEngine<TKey>` strategy pattern:

**MollieNative (default)** -- Mollie's Subscription API owns the cycle.

- A subscription gets its price from `IPlanPriceResolver<TKey>` when it is created: net amount,
  currency, tax rate and statement text. The default reads `CashierMollie:Plans` (below); register
  your own resolver to price per owner, for example to apply a VAT id. This library contains no
  tax logic. Mollie charges `Money.Gross(net, rate)`: `net x (1 + rate / 100)`, rounded once to the
  cent, half away from zero. Use the same function on your invoice.
- **Without a mandate**, the first cycle is paid through a Mollie checkout. When the webhook reports
  it paid, the subscription becomes active and is registered at Mollie, whose own first charge is
  one cycle later.
- **With a mandate**, the subscription is active at once, the first cycle is charged from the
  mandate, and Mollie takes over one cycle later.
- **On a trial** nothing is charged up front (without a mandate only the
  `PaymentMethodUpdateAmount` check, default 0.01); Mollie's first charge falls on the trial's end.
- A cycle is a **calendar month** (`Interval: Month`, the default), sent to Mollie as `"1 month"`.
  Mollie charges on the day of the start date each month, or on the month's last day where the
  month is shorter (31 January, 28 February, 31 March). That day is stored as `CycleAnchorDay`, so
  a SEPA debit that arrives days late does not move the end of the cycle. `Money` and
  `BillingCycle` hold the rules; use them on your invoice. `Interval: Days` with `CycleDays` gives
  fixed cycles, for example one day in a test run. Every payment Mollie makes arrives through the
  webhook and is recorded with its net amount and tax rate.
- **Cancel** ends a priced subscription with its paid cycle and stops Mollie at once; **resume**
  registers it again from that date.
- **`RepriceAsync(ownerId)`** re-resolves every active subscription of an owner and sends a changed
  amount to Mollie, effective from the next charge. Call it when the owner's tax treatment changes:
  the resolver is not consulted before each recurring charge, because Mollie charges on its own.
- A resolved currency other than `Currency` is rejected, never passed through.
- **Unpriced subscriptions stay local.** Mandate-only subscriptions and subscriptions created before
  0.6.0 have no price, and nothing is registered at Mollie for them. Up to 0.5.0 that was true of
  every subscription on this engine: it registered nothing, and nothing recurring was charged.
- **Payment default.** A failed cycle payment (first cycle, upgrade, or Mollie's own charge) puts
  the subscription `past_due`, which is not active, and dispatches `SubscriptionPastDue<TKey>`.
  `PayOutstandingAsync(owner, name)` returns a checkout for the oldest failed amount; it is a first
  payment, so it also creates a new mandate, and the Mollie subscription moves to it once paid.
  When nothing is outstanding, the subscription is active again (`SubscriptionPaymentRecovered`).
  A later successful cycle does not settle an earlier failed one. `Subscription.PastDueSince` records
  when it became `past_due`; check access with `ICashierService.HasAccess(subscription)`, which keeps
  a `past_due` subscription accessible for `Dunning:GraceDays` (see [Dunning](#dunning-mollienative)).
- <a id="dunning-mollienative"></a>**Dunning** (off by default, `CashierMollie:Dunning:Enabled`). A
  background job dispatches `DunningReminderDue<TKey>` on the reminder days (default 3 and 7 after
  `PastDueSince`; day 0 is `SubscriptionPastDue`), and on `CancelAfterDays` (default 14) cancels the
  subscription at Mollie and dispatches `SubscriptionCancelledForNonPayment<TKey>`; the debt stays
  payable through `PayOutstandingAsync`. Nothing is ever charged again automatically, and the
  library sends no e-mail: send yours from the events, linking to a page that calls
  `PayOutstandingAsync` (the reminder carries no checkout link, because creating one creates a
  Mollie payment). Safe with several instances: each step is claimed through the row's
  concurrency token, so a reminder is dispatched at most once. A `past_due` row from before 0.6.0
  has no `PastDueSince` and no access until the job fills it in from its oldest outstanding
  payment, counting reminder days already passed as sent.
- <a id="dunning-hold"></a>**Holding the cancellation.** To let a person check a case first,
  register an `IDunningHold<TKey>`. From `CancelAfterDays` on, the job asks it for each
  subscription before cancelling. The answer is a lease: `null` means held, otherwise the
  subscription is cancelled and the lease is disposed once `EndsAt` is saved (also when the
  cancellation fails or is aborted).

  For "the hold is set" to be true, **asking and setting must take the same lock**, one per
  subscription and across all your processes. The lease is held across the calls to Mollie, so a
  database lock keeps its connection busy for that long. Do not call `ProcessAsync` inside a
  transaction of your own: the lease would be freed before `EndsAt` is committed. An example with a
  PostgreSQL advisory lock, on your own `DbContext` (not the `CashierDbContext`); advisory lock keys
  are shared by the whole database, so pick keys nothing else there uses:

  ```csharp
  public sealed class ReviewHold(IDbContextFactory<AppDbContext> factory) : IDunningHold<string>
  {
      public async ValueTask<IAsyncDisposable?> TryAcquireAsync(
          Subscription<string> subscription, CancellationToken ct = default)
      {
          var db = await factory.CreateDbContextAsync(ct);
          try
          {
              await db.Database.BeginTransactionAsync(ct);
              await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({subscription.Id})", ct);
              if (!await db.DunningHolds.AnyAsync(h => h.SubscriptionId == subscription.Id, ct))
                  return db; // disposing it ends the transaction and frees the lock
          }
          catch
          {
              await db.DisposeAsync();
              throw;
          }

          await db.DisposeAsync();
          return null;
      }
  }

  services.AddScoped<IDunningHold<string>, ReviewHold>();
  ```

  ```csharp
  // Setting a hold: same lock, then look whether it is too late.
  // id: the subscription's id; db: your context; cashierDb: the CashierDbContext.
  await using var tx = await db.Database.BeginTransactionAsync(ct);
  await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({id})", ct);
  var subscription = await cashierDb.Subscriptions.AsNoTracking().SingleAsync(s => s.Id == id, ct);
  if (subscription.EndsAt is not null)
      return false; // already cancelled: do not report the hold as set
  db.DunningHolds.Add(new DunningHold { SubscriptionId = id });
  await db.SaveChangesAsync(ct);
  await tx.CommitAsync(ct);
  return true;
  ```

  What stays open:
  - Without a shared lock (a lease that does nothing), a hold set while a cancellation is running
    is reported as set and the subscription is cancelled all the same.
  - If a cancellation reached Mollie but was not recorded (the process died, the save failed, the
    answer was lost), `EndsAt` is empty although Mollie no longer charges, and a hold set
    afterwards does not undo that. Check the subscription at Mollie if that matters.
  - It holds only the cancellation: reminders are unchanged, and `HasAccess` still ends after
    `GraceDays`. A cancellation by your own code or by Mollie is not asked about.

  While held, Mollie is not called, `EndsAt` stays empty, no event is dispatched, and the next pass
  asks again. If `TryAcquireAsync` throws, the subscription is not cancelled, the error is logged
  and the others are processed; if it never returns, the pass stops there, so bound your wait. With
  several holds registered only the last one counts, as usual in the container.
- **Termination for good cause.** `CancelImmediatelyWithRefundAsync(owner, name)` ends the
  subscription now, at Mollie too, and refunds the unused whole days of the paid cycle. An ordinary
  `CancelAsync` refunds nothing and runs to the end of the paid cycle.
- **Not measured yet:** how Mollie books an amount change in the middle of a cycle. A cycle payment
  that arrives at a different amount than the stored price is recorded and logged as a warning.

```json
{
  "CashierMollie": {
    "WebhookUrl": "https://example.com/cashier/webhook",
    "Interval": "Month",
    "DefaultTaxRatePercent": 19,
    "Plans": {
      "pro":  { "Amount": "9.99",  "Description": "Pro, monthly" },
      "team": { "Amount": "24.99", "Description": "Team, monthly", "TaxRatePercent": 19 }
    }
  }
}
```

**Managed** -- runs its own billing cycle locally. Schedules `OrderItem` records with `ProcessAt` dates and creates on-demand recurring payments via Mollie mandates. Requires the `CashierBackgroundService` (registered automatically).

> **`Managed` adds no tax.** It charges `OrderItem.UnitPrice * Quantity` exactly as stored and
> leaves `Payment.TaxRatePercent` null (unknown, not 0 %), also when the plan has a `TaxRatePercent`. Set `UnitPrice` to the amount the
> customer pays, for example `Money.Gross(net, rate)`, and compute the invoice tax yourself.

A due item that is not billed is logged and counted: meter `CashierMollie`, counter
`cashier.billing.skipped`, tag `reason`. It counts on every run, so a steady rate means something
stays unbilled. `cancelled` also covers a grace period, which is expected; alert on `no_mandate`,
`unpriced`, `no_customer`, `failed`, `lookup_failed` and `no_pending_item`.

```json
{
  "CashierMollie": {
    "BillingEngine": "Managed",
    "ProcessingInterval": "01:00:00"
  }
}
```

> **Set `BillingEngine` explicitly, even when you want the default.** The two engines have
> different **failure** semantics -- see
> [who retries a failed payment](#who-retries-a-failed-payment-read-before-handling-orderpaymentfailed).
> An application that never sets the key stands on the default *implicitly*, so a change to the
> default would not be a configuration change for you -- it would be a silent behaviour change in
> your failure path. The default is therefore part of this library's public contract:
> **changing it is a breaking change** and would only ship in a major version.
>
> The engine actually in effect is written to the log at startup, so you can confirm which
> semantics you are running rather than infer them.

## Coupons

A coupon is validated and recorded when the subscription is created, and on the `Managed` engine it
reduces every recurring charge until its cycles are used up. **`MollieNative` does not apply coupons:**
it records the redemption and Mollie charges the full price.

> **What changed, and what it depends on.** Up to and including 0.4.0, `WithCoupon()` stored the
> code and nothing read it: full price, no redemption, no event, no error. It is wired now, and the
> effect differs by engine -- deliberately, because one of them charges nothing to discount:
>
> | | `Managed` | `MollieNative` (default) |
> |---|---|---|
> | Code validated on create | yes -- unknown code throws | yes |
> | Redemption recorded | yes | yes |
> | Recurring charge reduced | **yes**, by the handler's discount, until `Times` cycles are spent | **no** -- Mollie charges the full price on its own schedule, and the library logs a warning |
>
> A cycle discounted to 0 is delivered without a payment (`Managed`): no call to Mollie, an order
> over 0, one coupon cycle spent, and the next cycle is charged as usual.
>
> A discount never produces a negative charge, and a cycle is consumed **only after the discounted
> payment succeeded** -- otherwise a failed charge would silently spend one of the customer's
> cycles.
>
> Two limits worth knowing: the discount is not stored on the order item, so the reduction is
> visible in the Mollie payment and the log rather than in a local column (a schema change, listed
> in [BACKLOG.md](BACKLOG.md)); and if a redeemed coupon is later removed from configuration, the
> full amount is charged and a warning is logged -- the redemption is not silently treated as
> absent.

```csharp
var couponService = serviceProvider.GetRequiredService<ICouponService<string>>();

// Validate (throws CashierException if the code is unknown)
Coupon coupon = await couponService.ValidateAsync("LAUNCH10", user);

// Redeem for a named subscription -- requires that the subscription already exists.
// Records the redemption; does NOT change what is charged.
await couponService.RedeemAsync(user, "LAUNCH10", "default");

// Compute the discount yourself, then apply it to your own pricing.
decimal discount = couponService.GetHandler(coupon.HandlerType)
    .CalculateDiscount(coupon, amount: 29.00m, quantity: 1);
```

Configure coupons in `appsettings.json` (default `ConfigCouponRepository`) or register your own
`ICouponRepository`. The section is an **object keyed by coupon code**, and the reader looks for
`HandlerType`, `Times` and `Context` -- the keys below are the ones the code actually reads:

```json
{
  "CashierMollie": {
    "Coupons": {
      "LAUNCH10": {
        "HandlerType": "percentage",
        "Times": 3,
        "Context": { "percentage": "10" }
      },
      "FLAT5": {
        "HandlerType": "fixed",
        "Times": 0,
        "Context": { "amount": "5.00", "currency": "EUR" }
      }
    }
  }
}
```

`HandlerType` must be `percentage` or `fixed`; anything else -- including an empty string -- throws
when the handler is resolved. `Times` is the number of billing cycles the redemption is recorded for.

## Credits

Manage per-user account credit balances:

```csharp
var creditService = serviceProvider.GetRequiredService<ICreditService<string>>();

// Add credit
await creditService.AddCreditAsync(user, 25.00m, "EUR", "Referral bonus");

// Check balance
decimal balance = await creditService.GetBalanceAsync(user, "EUR");

// Apply credit (returns amount actually applied, capped at balance)
decimal applied = await creditService.ApplyCreditAsync(user, 10.00m, "EUR");
```

## One-off Charges

Create single payments using the fluent `IChargeBuilder`:

```csharp
var result = await _cashier.NewCharge(user, 49.99m, idempotencyKey: $"addon-{orderId}")
    .WithDescription("Premium add-on")
    .CreateAsync();

if (result.RequiresAction)
    return Redirect(result.CheckoutUrl!);
```

The key is **required**: your identifier for this intended charge, up to 255 characters, unique per
owner. It is stored in `cashier_charges` before Mollie is called. It appears in logs, exception
messages and `ChargeUnresolved<TKey>`, so use no personal data in it. The amount can have two
decimal places at most.

- **Same key, same content: one charge,** however much later you repeat. You get the charge already
  recorded back. After a crash or a lost answer the library first looks for the payment at Mollie
  (metadata `cashier_charge`) and records it.
- **Same key, other amount, currency, description or metadata:** `ChargeConflictException`.
- **`ChargeUnresolvedException`** means you do not know yet whether the customer was charged. Repeat
  later **with the same key**; a new key charges again. A request Mollie does not show is sent again
  only 5 minutes after it was last sent, and a process held up for more than a minute before sending
  does not send at all. If Mollie cannot be asked at all, nothing is sent and
  `ChargeUnresolved<TKey>` is raised once.
- **Mollie refusing the request** (4xx, except 408, 409 and 429) frees the key: nothing was charged.
- `RequiresAction` is true only with a `CheckoutUrl`. A repeat of a finished checkout has neither;
  read `Payment.Status`.
- A charge that failed or expired stays under its key. Use a new key to charge again.
- **Call it outside a database transaction** (`InvalidOperationException` otherwise): the stored
  intent must survive a rollback. `CreateAsync` saves your context, including other pending changes.
- **A new customer:** save `user.MollieCustomerId` after the call. A repeat takes the customer from
  the stored charge.
- The webhook records a charge whose record was lost, without a repeat from you.
- **A throwing handler does not undo the call.** `OrderCreated` and, for a charge Mollie reports
  paid or failed at once, `OrderPaymentPaid`/`OrderPaymentFailed` go through the event outbox: the
  handler's exception is logged, the event is dispatched again later, and `CreateAsync` returns the
  charge. With `Outbox:Enabled = false` (or its table missing) the exception is only logged: the
  call still returns, and that event is not dispatched again.

## Refunds

Issue partial or complete refunds for payments:

```csharp
var refundService = serviceProvider.GetRequiredService<IRefundService<string>>();

// Partial refund (pass the Payment<TKey> entity). The key names this intended refund.
var refund = await refundService.RefundAsync(payment, "order-1042-goodwill", 10.00m, "Partial refund");

// Full refund
var fullRefund = await refundService.RefundCompletelyAsync(payment, "order-1042-full");
```

**The key.** Repeat a call with the same key to get the same refund, or to finish it after a crash.
It never pays twice. A new refund needs a new key; the same key with another amount or description
throws `RefundConflictException`. Keys are unique per payment and at most 255 characters; keys
starting `cashier:` belong to the library.

**Crash safety.** The request is stored in `cashier_refund_requests`, and the amount booked on the
payment, in one save before Mollie is called. Mollie gets an `Idempotency-Key` and the refund
metadata `cashier_refund`. **A stored request is sent at most once.** A repeat lists the payment's
refunds and records the one carrying that metadata; it does not send again, because Mollie keeps
the key for one hour only and a sender held up for longer could still deliver its request. A request
is sent later only if it was never sent, or if the attempt certainly changed nothing (rejected
credentials, rate limit, no connection). Do not call `RefundAsync` inside a database transaction (it
throws).

**Unclear outcome.** `RefundPendingException` means the refund is stored and booked, but not
confirmed. Do not refund it by other means: repeat with the same key, or wait for the recovery job
(`RefundRecovery`, on by default, every five minutes; every instance may run it).

`RefundUnresolved<TKey>` is raised once when a person has to decide: Mollie still lists no refund a
day after the request, or the payment shows more refunded than can be told apart. **This includes a
process that died just before or during the call: that refund is not made until you act.** The
amount stays booked. Check the Mollie dashboard. If the refund was not made, call
`DiscardPendingAsync(payment, key)` with the key from the event, then refund again with a new key.
It releases the booking and uses up the old key; if Mollie lists the refund after all, it records it
instead. A request still on its way can arrive after you discarded it: it is then booked again and
logged, but if you have refunded again meanwhile, the customer is paid twice. Do not delete rows of
`cashier_refund_requests` yourself.

`RefundFailed<TKey>` reports a refund that is `failed` or `canceled` at Mollie, or that Mollie
refused when the job sent it; its booking is released. Its key stays used: refund again with a new
one. The recovery job and the payment webhook ask Mollie about recorded refunds that are still
`queued`, `pending` or `processing`.

The refunds of `CancelImmediatelyWithRefundAsync` and of an upgrade are stored in the same save as
the end of the old subscription. What is not confirmed yet is reported as `PendingGross`, not as
`UnrefundedNet`.

**Refunds made elsewhere.** The payment webhook compares Mollie's refunded amount, plus the open
requests Mollie does not list, with `Payment.AmountRefunded` and dispatches
`ExternalRefundReceived<TKey>` for the difference.

**Limits.** Check these in your dashboard:

- A refund stays counted if it failed and Mollie no longer returns it, if it turned `failed` after
  it was `refunded`, or if it was recorded by a version before 0.6.0. The payment then looks more
  refunded than it is, and a new refund of that amount is refused.
- A `MollieOptions.RetryPolicy` that repeats requests also repeats the refund call. A retry that
  runs more than an hour after the first attempt can pay twice; do not retry `POST` requests there.
- A process held up for good between storing and sending leaves a refund that is never made. You
  learn of it through `RefundUnresolved<TKey>` only, so handle that event.

Not measured against Mollie's test mode.

## Payment Method Update

Allow users to update their payment method:

```csharp
var result = await _cashier.UpdatePaymentMethodAsync(user);
// Redirect user to result.CheckoutUrl to complete the update
```

## First Payment & Mandates

Mollie uses [mandates](https://docs.mollie.com/docs/mandates) for recurring payments. A mandate authorizes you to charge the customer's payment method on a recurring basis.

CashierMollie handles this automatically:

**If the user already has a mandate** (`MollieMandateId` is set on the `IBillable`):
- The subscription is activated immediately
- No checkout redirect needed

**If the user has no mandate**:
- A "first payment" is created via the Mollie API
- The user is redirected to Mollie's checkout to authorize recurring payments
- After successful payment, Mollie sends a webhook to activate the subscription

```csharp
var result = await _cashier.NewSubscription(user, "default", "pro")
    .CreateAsync();

if (result.RequiresAction)
{
    // Redirect to Mollie checkout for mandate creation
    return Redirect(result.CheckoutUrl!);
}

// Already has mandate -- subscription is active
```

You can force mandate-only mode (authorization without charging):

```csharp
var result = await _cashier.NewSubscription(user, "default", "pro")
    .WithMandateOnly()
    .CreateAsync();
```

## Security

### The webhook trust invariant -- read this before writing your own handler

**Mollie webhooks are not signed.** There is no HMAC, no shared secret, and no way to prove a
request came from Mollie. Your webhook endpoint must be publicly reachable, so anyone on the
internet can POST anything to it.

CashierMollie is safe under that assumption because of one deliberate rule:

> **The webhook body is untrusted input. The only thing ever read from it is the `id` field, and
> that is used solely as a lookup key. Every value that changes state -- status, amount, refunds,
> chargebacks -- is fetched from Mollie over an authenticated API call.**

That is an **invariant, not an implementation detail**, and it can be broken from the outside:

```csharp
// DANGEROUS -- do not do this in a custom handler.
// Saves one API call and turns a public, unauthenticated endpoint into a
// "mark any payment as paid" primitive for anyone who can guess a payment ID.
[HttpPost("mollie-webhook")]
public async Task<IActionResult> Handle([FromForm] string id, [FromForm] string status)
{
    if (status == "paid") await _orders.MarkPaidAsync(id); // trusts the body
    return Ok();
}
```

The safe version never believes the payload:

```csharp
[HttpPost("mollie-webhook")]
public async Task<IActionResult> Handle([FromForm] string id)
{
    await _webhook.HandlePaymentAsync(id); // re-fetches from Mollie internally
    return Ok();
}
```

**If you use `UseCashierWebhook()`, this is handled for you.** If you implement your own endpoint
around `IWebhookService`, you take ownership of the invariant. Treat the payload as nothing more
than a hint that *something* about payment `id` may have changed.

Additional hardening worth applying: rate-limit the endpoint (it is public and unauthenticated by
nature), and do not log the raw body at info level -- it is attacker-controlled.

## Webhooks

> **Before customising anything here, read [The webhook trust invariant](#the-webhook-trust-invariant----read-this-before-writing-your-own-handler).**
> Mollie does not sign webhooks; safety depends on never trusting the request body.

Mollie uses webhooks to notify your application about payment status changes. CashierMollie provides two approaches.

### Webhook middleware (recommended)

The simplest approach -- register the middleware and CashierMollie handles everything:

```csharp
app.UseCashierWebhook(); // Handles POST requests to /cashier/webhook
```

The middleware:
1. Intercepts POST requests to the configured **`WebhookPath`** (not `WebhookUrl` -- see [Configuration](#configuration))
2. Reads the `id` form field (Mollie payment ID)
3. Fetches the payment status from Mollie's API
4. Updates the local payment record
5. Dispatches events
6. Returns HTTP 200 on success or business logic errors; HTTP 500 on infrastructure errors (so Mollie retries)

### Manual webhook handling

If you need more control, inject `IWebhookService` directly:

```csharp
[ApiController]
[Route("billing")]
public class BillingWebhookController : ControllerBase
{
    private readonly IWebhookService _webhook;

    public BillingWebhookController(IWebhookService webhook)
    {
        _webhook = webhook;
    }

    [HttpPost("mollie-webhook")]
    public async Task<IActionResult> HandleMollieWebhook([FromForm] string id)
    {
        await _webhook.HandlePaymentAsync(id);
        return Ok();
    }
}
```

> **⚠️ You have just taken ownership of the webhook trust invariant.** The handler above is safe
> only because it passes `id` and nothing else -- `HandlePaymentAsync` re-fetches the payment from
> Mollie. Mollie does **not** sign webhooks, so any additional form field you bind here is
> attacker-controlled. Do not use the payload to decide payment state, however tempting it is to
> skip the extra API call. See [Security](#security) for the failure mode in full, and rate-limit
> this endpoint in production.

### When a charge stays unclear

Each case logs an **Error** that names the charge and what to do. Alert on these, the default event
dispatcher does nothing.

- **"no answer from Mollie"** (with `ChargeUnresolvedException`): repeat with the same key.
- **"Mollie could not be asked"** (exception, `ChargeUnresolved<TKey>` once): repeat once Mollie
  answers, or search the dashboard for the `cashier_charge` value.
- **"two payments"** (`ChargeUnresolved<TKey>`): check both in the dashboard, refund one if both are
  paid.
- **"does not fit the stored charge"** (`ChargeUnresolved<TKey>`): compare with `cashier_charges`,
  refund the payment if it is not owed.
- **"a one-off charge that is not stored"**: check for a restored or wrong database.

Never use a new key to get past an unclear charge. A charge you do not repeat stays without
`MolliePaymentId` until Mollie's webhook records it:
`SELECT * FROM cashier_charges WHERE MolliePaymentId IS NULL` lists the open ones.

## Events

CashierMollie dispatches domain events throughout the subscription and payment lifecycle via `ICashierEventDispatcher`.

### Who retries a failed payment? (read before handling `OrderPaymentFailed`)

Events are **notifications, not instructions** -- but do not read that as "you can ignore them".
The library **never charges a failed amount again** and sends no customer notification; on
either engine it can keep a dunning schedule for you ([Dunning](#dunning-mollienative)). What happens after a failure depends on the billing engine:

| Engine | What happens | What you still own |
|--------|--------------|--------------------|
| `MollieNative` (default) | **The subscription is locked.** From 0.6.0 a failed priced payment puts it `past_due` (not active) and dispatches the past-due event (see [Available events](#available-events)). Mollie does not charge the failed amount again; `PayOutstandingAsync` gives the customer a checkout for it, and paying everything outstanding unlocks the subscription. Unpriced subscriptions (mandate-only, or created before 0.6.0) are not charged at all, so nothing fails. | Telling the customer. With `Dunning:Enabled` the library keeps the schedule (reminder events, access grace period through `HasAccess`, cancellation at Mollie on day 14 by default); without it, grace period and giving up are yours too. |
| `Managed` | **The subscription is locked, as on `MollieNative`** (since 0.6.0-beta.8). Every charge is a row in `cashier_payments`; a charge Mollie refuses, or one its webhook later reports failed (a returned SEPA debit, a declined card), puts the subscription `past_due` and dispatches the past-due event. The order item is consumed either way, and later cycles are not charged while it is `past_due`. `PayOutstandingAsync` gives the customer a checkout; once paid, the next order item charges the new mandate. | Telling the customer, as above. With `Dunning:Enabled` the subscription ends locally on `CancelAfterDays` (nothing is registered at Mollie on this engine). |

**On `Managed` before 0.6.0-beta.8** the failed order item was left unconsumed and retried on every
processing pass, without limit, and a charge that failed after Mollie accepted it went unnoticed:
the webhook found no local row for it.

### Available events

| Event | Description |
|-------|-------------|
| `SubscriptionCreated<TKey>` | A new subscription was activated |
| `SubscriptionCancelled<TKey>` | A subscription was cancelled |
| `SubscriptionResumed<TKey>` | A cancelled subscription was resumed |
| `SubscriptionPlanSwapped<TKey>` | A subscription plan was changed |
| `SubscriptionUpgraded<TKey>` | `UpgradeAsync` replaced subscriptions with a new one; carries the credit, charge and refunds for the invoice |
| `SubscriptionPastDue<TKey>` | A priced cycle payment failed; the subscription is `past_due` and no longer active |
| `SubscriptionPaymentRecovered<TKey>` | The last outstanding payment of a `past_due` subscription was paid; it is active again |
| `DunningReminderDue<TKey>` | Dunning reminder day reached for a `past_due` subscription (`Dunning:Enabled`); carries the oldest outstanding payment, the total, days past due, reminder number and whether access has ended |
| `SubscriptionCancelledForNonPayment<TKey>` | Dunning cancelled a `past_due` subscription on `Dunning:CancelAfterDays` (at Mollie on MollieNative), unless an [`IDunningHold`](#dunning-hold) held it; the debt stays payable |
| `SubscriptionQuantityUpdated<TKey>` | Subscription quantity was updated |
| `OrderPaymentPaid<TKey>` | A payment was successfully processed |
| `OrderPaymentFailed<TKey>` | A payment attempt failed -- see [who retries](#who-retries-a-failed-payment-read-before-handling-orderpaymentfailed) |
| `FirstPaymentPaid<TKey>` | First payment (mandate creation) succeeded |
| `FirstPaymentFailed<TKey>` | First payment (mandate creation) failed |
| `MandateCleared<TKey>` | Owner's mandate was removed |
| `CouponApplied<TKey>` | A coupon was redeemed on a subscription |
| `CreditAdded<TKey>` | Credit was added to owner's balance |
| `CreditApplied<TKey>` | Credit was consumed from owner's balance |
| `RefundInitiated<TKey>` | A refund was initiated |
| `RefundFailed<TKey>` | The recovery found a refund `failed` or `canceled` at Mollie, or Mollie refused it when the job sent it; its booking is released |
| `RefundUnresolved<TKey>` | A stored refund cannot be finished without risking a second payout; see [Refunds](#refunds) |
| `ChargebackReceived<TKey>` | A chargeback was received |
| `ExternalRefundReceived<TKey>` | A refund made outside `IRefundService`, for example in the Mollie dashboard; carries only the newly refunded amount. No subscription is changed |
| `FirstPaymentPaidAfterCancellation<TKey>` | A first payment was paid although its subscription had been cancelled. Nothing starts and nothing is refunded: that is yours. `OrderPaymentPaid` fires too |
| `SubscriptionStoppedAtMollie<TKey>` | The [subscription sync](#subscriptions-mollie-stops-by-itself) found a subscription that Mollie stopped itself |
| `OrderCreated<TKey>` | A new order was created |
| `OrderProcessed<TKey>` | Dispatched when the `Managed` engine has billed an order item and written the order header for it. Carries the order id. Never dispatched before 0.5.0, because nothing created an order header outside one-off charges. |
| `ChargeRecordingFailed<TKey>` | `Managed` engine: Mollie accepted a charge for an order item, but storing it locally failed. Carries the order item, subscription, Mollie payment id, amount and currency. The item stays due and no `OrderPaymentFailed` is dispatched; alert an operator and reconcile against Mollie. |
| `ChargeLookupFailed<TKey>` | `Managed` engine: a cycle charge was interrupted and Mollie could not be asked whether its payment exists, `ChargeLookupMaxAttempts` passes in a row (default 24). Carries the order item, subscription, Mollie customer id, the number of attempts and the last error. Dispatched once per item; the item stays due and uncharged while the answer is missing, and later passes keep asking. Check the customer's payments at Mollie for metadata `cashier_order_item`. |
| `ChargeUnresolved<TKey>` | A one-off charge has an unknown outcome and Mollie could not be asked, a payment does not fit its stored charge, or a charge got a second payment (with the outbox off or its row purged, a redelivered webhook raises it, and `OrderCreated`, again). Carries your key, the Mollie customer id, the `cashier_charge` reference, amount and the reason. Check the Mollie dashboard before charging again. |

### Handling events

Implement `ICashierEventDispatcher` and register it in DI:

```csharp
using CashierMollie.Events;
using CashierMollie.Interfaces;

public class CashierEventHandler : ICashierEventDispatcher
{
    private readonly ILogger<CashierEventHandler> _logger;

    public CashierEventHandler(ILogger<CashierEventHandler> logger)
    {
        _logger = logger;
    }

    public Task DispatchAsync<T>(T @event, CancellationToken ct = default) where T : notnull
    {
        return @event switch
        {
            SubscriptionCreated<string> e =>
                OnSubscriptionCreated(e, ct),

            SubscriptionCancelled<string> e =>
                OnSubscriptionCancelled(e, ct),

            OrderPaymentPaid<string> e =>
                OnPaymentReceived(e, ct),

            OrderPaymentFailed<string> e =>
                OnPaymentFailed(e, ct),

            _ => Task.CompletedTask
        };
    }

    private async Task OnSubscriptionCreated(SubscriptionCreated<string> e, CancellationToken ct)
    {
        _logger.LogInformation("Subscription '{Name}' created for user {UserId}",
            e.Subscription.Name, e.OwnerId);

        // Send welcome email, provision resources, etc.
    }

    private async Task OnSubscriptionCancelled(SubscriptionCancelled<string> e, CancellationToken ct)
    {
        _logger.LogInformation("Subscription '{Name}' cancelled for user {UserId}",
            e.Subscription.Name, e.OwnerId);
    }

    private async Task OnPaymentReceived(OrderPaymentPaid<string> e, CancellationToken ct)
    {
        _logger.LogInformation("Payment {PaymentId} received: {Amount} {Currency}",
            e.Payment.MolliePaymentId, e.Payment.Amount, e.Payment.Currency);

        // Create invoice, send receipt, etc.
    }

    private async Task OnPaymentFailed(OrderPaymentFailed<string> e, CancellationToken ct)
    {
        _logger.LogWarning("Payment {PaymentId} failed for user {UserId}",
            e.Payment.MolliePaymentId, e.OwnerId);

        // Notify user, retry logic, etc.
    }
}
```

Register your handler in DI (before `AddCashierMollie` or using `Replace`):

```csharp
// Option A: Register before AddCashierMollie
builder.Services.AddScoped<ICashierEventDispatcher, CashierEventHandler>();
builder.Services.AddCashierMollie<string>(builder.Configuration);

// Option B: Or after -- TryAddSingleton won't overwrite your registration
builder.Services.AddCashierMollie<string>(builder.Configuration);
builder.Services.AddScoped<ICashierEventDispatcher, CashierEventHandler>();
```

If you don't register a handler, CashierMollie uses a built-in `NullCashierEventDispatcher` that silently discards all events.

#### When a handler throws

**Webhook (outbox, on by default):** every event of a webhook call is stored in
`cashier_outbox_events` and then dispatched, in the order it arose (for a first payment:
`SubscriptionCreated`, `OrderPaymentPaid`, `FirstPaymentPaid`). A handler that throws does not end
the call: the exception is logged, the events after it are dispatched, and the webhook answers 200.
`OutboxBackgroundService` dispatches the failed event again, after one minute and then with a
doubling wait of at most an hour, up to `Outbox:MaxAttempts` (25, about a day); after that the row
stays with `LastError` and an error is logged.

- **At least once.** An event is marked dispatched only after its handler returned. A process that
  dies in between dispatches it again, and a retried event can arrive after later ones. Make
  handlers idempotent (key on the payment or subscription id).
- **Once per event.** Each row has a unique `DedupKey` (e.g. `OrderPaymentPaid:<payment id>`): the
  same event arising twice, for example from two webhook calls at once, is stored and dispatched
  once.
- **Stored with its state:** every webhook event is saved in the same `SaveChanges` as the change
  it reports: `OrderPaymentPaid`, `OrderPaymentFailed`, `FirstPaymentPaid`, `FirstPaymentFailed`
  and `SubscriptionCreated` with the payment's new status (and the activation),
  `ChargebackReceived`, `SubscriptionPastDue` and `SubscriptionPaymentRecovered` with theirs. If a
  later step of the call throws, or the process stops, the events already saved are dispatched by
  the background job.
- **A failed handler's unsaved changes are discarded.** Handlers usually share the scoped
  `DbContext`; what a throwing handler added or changed and did not save is detached before the
  outbox records the failure, so it is neither committed nor able to break that save.
- A redelivered event is rebuilt from JSON: its entities are copies as they were when the event
  arose, without navigation properties (`Payment.Subscription`, `Subscription.OrderItems`).
- `Outbox:Enabled = false` restores the old behaviour and needs no table: the webhook dispatches
  directly, a throwing handler ends the call with 500, and the events after it are lost (Mollie's
  retry finds nothing new and dispatches nothing).

**Dunning job, and the `Managed` engine after a charge** (`OrderProcessed`,
`ChargeRecordingFailed`, `ChargeLookupFailed`): these do not use the outbox. The exception is logged, and the event is
not repeated. Catch inside your handler, and keep your own record of work that must be retried.

**Creating a subscription:** when it is active at once (a mandate exists, a trial with a mandate,
or mandate-only), `SubscriptionCreated` is stored in the same save as the activation and dispatched
through the outbox. A throwing handler does not make the create throw, as a repeated create would
make a second subscription; the event is retried. With the outbox off the exception is logged.

## Database Schema

CashierMollie creates ten tables via the `ApplyCashierMollie<TKey>()` model builder extension:

### Upgrading: crash-safe refunds need a new table (unreleased)

Add a migration: it creates `cashier_refund_requests` and changes nothing else; existing rows stay
valid. Refunds made before the upgrade have no request and are not resumed. In code, `RefundAsync`
and `RefundCompletelyAsync` take an idempotency key as their second argument, and an own
`IMollieClientService` needs `metadata` on `CreateRefundAsync` and `ListRefundsAsync`.

### Upgrading: `AmountRefunded` is a concurrency token (unreleased)

`cashier_payments.AmountRefunded` is now an EF concurrency token. The table does not change and no
migration is needed; your next migration only updates the model snapshot. Code of your own that saves
a stale `Payment<TKey>` over a newer refunded amount now gets a `DbUpdateConcurrencyException`.

### Upgrading from 0.6.0-beta.10: one-off charges need a key and a table

`NewCharge(owner, amount)` is now `NewCharge(owner, amount, idempotencyKey)` and
`WithIdempotencyKey` is gone. One `dotnet ef migrations add` picks up the new table
`cashier_charges` and the nullable column `cashier_subscriptions.Metadata` (JSON; lets a `Managed`
subscription created through checkout keep its metadata); no existing row changes. Apply it before
you deploy: without it every subscription query and `NewCharge` fail.

In your code:

- Pass a key that is stable for one intended charge (an order or invoice id), not a fresh GUID.
- Catch `ChargeUnresolvedException` (repeat later with the same key) and `ChargeConflictException`.
- Call `NewCharge` outside a database transaction.
- A payment Mollie reports `paid` or `failed` at once now has `PaidAt` or `FailedAt`.

**Going back:** roll back the package and your code, and **leave the table**. Older versions ignore
it. Reverting the migration drops the stored keys, so a later repeat could charge again. Repeat or
check every charge without `MolliePaymentId` first; the old version protects a repeat for one hour only.

| `cashier_charges` column | Type | Description |
|---|---|---|
| `Id`, `OwnerId` | `bigint`, your key type | Primary key, owner |
| `IdempotencyKey`, `KeyHash` | `varchar(255)`, `varchar(64)` | Your key; unique per owner on the hash |
| `Fingerprint` | `varchar(64)` | Hash of amount, currency, description and metadata |
| `Reference` | `varchar(32)`, unique | The payment's metadata `cashier_charge` |
| `MollieCustomerId`, `MollieMandateId`, `MolliePaymentId` | `varchar(255)` | Mandate null for a checkout; payment null until recorded |
| `Amount`, `Currency` | `decimal(18,4)`, `varchar(3)` | The amount |
| `AttemptedAt`, `UnresolvedSince` | `datetimeoffset` | Last request; set while Mollie could not be asked |
| `CreatedAt`, `UpdatedAt`, `RowVersion` | | Bookkeeping and concurrency |

### Upgrading to 0.6.0: new columns, and MollieNative starts charging

**Read the behaviour change before you migrate.** From 0.6.0 a `MollieNative` subscription with a
price is registered at Mollie and charged every calendar month; up to 0.5.0 nothing recurring was
charged. Every plan you create subscriptions for needs a price (`CashierMollie:Plans` or your own
`IPlanPriceResolver<TKey>`), or creating one throws. Subscriptions that already exist have no price
and keep behaving as before; `RepriceAsync` does **not** price them, because it only touches
subscriptions that are already priced. The full list is in the [CHANGELOG](CHANGELOG.md).

The schema only grows -- every new column is nullable or has a default, so existing rows are
unchanged. One `dotnet ef migrations add` against your context picks up:

| Table | New columns |
|---|---|
| `cashier_subscriptions` | `PriceNet`, `TaxRatePercent` (`decimal(18,4)` null), `Description` (`varchar(255)` null), `CycleValueNet` (`decimal(18,4)` null), `ReplacedBySubscriptionId` (`bigint` null), `CycleAnchorDay` (`int` null, from 0.6.0-beta.4), `PastDueSince` (`datetimeoffset` null), `DunningRemindersSent` (`int`, default 0) (both since 0.6.0-beta.7) |
| `cashier_payments` | `AmountNet`, `TaxRatePercent` (`decimal(18,4)` null), `CreditNet` (`decimal(18,4)`, default 0), `SettlesPaymentId` (`bigint` null, indexed) |
| `cashier_order_items` | `RowVersion` (`bigint` on PostgreSQL, default 0; since 0.6.0-beta.9). The Managed engine claims an item through it before charging, so several instances can run the billing pass; without the column the pass fails |

`past_due` is a new value of `cashier_subscriptions.Status`; if you filter on status yourself, decide
what it means for you.

### Upgrading to 0.5.0: three schema changes, one migration

0.5.0 changes the generated schema, so **a migration is required** -- `dotnet ef migrations add`
against your own context will pick all three up:

1. **Every `decimal` column now declares `decimal(18,4)`.** Until 0.4.0 none of the 13 money
   columns set a precision, so the provider chose: unconstrained `numeric` on PostgreSQL, `TEXT`
   on SQLite, `decimal(18,2)` on SQL Server. Measured on a real SQL Server, `11.3862` came back as
   `11.39` while PostgreSQL returned it whole -- the same code storing two different amounts
   depending on where it ran. Four places, not two: Mollie exchanges amounts with two decimal
   places and a calculation needs room beneath them.
2. **`cashier_order_items.Discount`** is now written when an item is charged. The column already
   existed; nothing in the library read or wrote it.
3. **`cashier_order_items.Metadata`** is new.

**What this does to data you already have**, by provider:

| Provider | Before | After | Effect on stored rows |
|---|---|---|---|
| SQL Server | `decimal(18,2)` | `decimal(18,4)` | **Widening.** Nothing is lost. |
| PostgreSQL | `numeric` (unbounded) | `numeric(18,4)` | **Narrowing**, but only for values with more than four decimal places. Nothing in 0.4.0 could produce one -- amounts come from Mollie with two places and proration throws -- so in practice no row changes. Check first if you write these columns yourself. |
| SQLite | `TEXT` | `TEXT` | No change; SQLite ignores decimal facets. |

Nothing above alters an amount already charged. If you do hold values with more than four decimal
places in these columns, migrate them yourself before applying this -- the database will round them
and will not tell you.

### `cashier_subscriptions`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `Name` | `varchar(255)` | The subscription **slot** for this owner, not a display name -- lets one owner hold several subscriptions at once, and is what `Subscribed(name)` matches. Convention: your **product** (e.g. `"acme-app"`). Defaults to `"default"`. Matched literally, so changing it orphans the subscription. |
| `Plan` | `varchar(255)` | The plan id (e.g. `"pro-monthly"`). On `MollieNative` its price comes from `IPlanPriceResolver<TKey>`; on `Managed` it is a label and the order item carries the price |
| `MollieSubscriptionId` | `varchar(255)?` | Mollie subscription ID |
| `MollieCustomerId` | `varchar(255)?` | Mollie customer ID |
| `Status` | `varchar(50)` | `active`, `cancelled`, `past_due`, `pending`, `paused` |
| `Quantity` | `int?` | Subscription quantity. ⚠️ **Not read by any billing path** -- see [Quantity management](#quantity-management) |
| `TrialEndsAt` | `datetimeoffset?` | End of trial period |
| `EndsAt` | `datetimeoffset?` | End of subscription / grace period |
| `CycleStartedAt` | `datetimeoffset?` | Start of current billing cycle |
| `PriceNet` | `decimal(18,4)?` | Net price Mollie charges from the next payment on (0.6.0). Null: unpriced, nothing at Mollie |
| `TaxRatePercent` | `decimal(18,4)?` | Tax rate belonging to `PriceNet` (0.6.0) |
| `Description` | `varchar(255)?` | Statement text sent to Mollie (0.6.0) |
| `CycleValueNet` | `decimal(18,4)?` | Net value of the paid current cycle; what an upgrade credits pro rata (0.6.0) |
| `ReplacedBySubscriptionId` | `bigint?` | The subscription that replaced this one in an upgrade (0.6.0) |
| `CycleAnchorDay` | `int?` | Day of the month Mollie charges a monthly subscription on (0.6.0) |
| `PastDueSince` | `datetimeoffset?` | When it became `past_due`; dunning days and the access grace period count from here (0.6.0) |
| `DunningRemindersSent` | `int` | Dunning reminders dispatched since `PastDueSince` (0.6.0) |
| `CreatedAt` | `datetimeoffset` | Record creation timestamp |
| `UpdatedAt` | `datetimeoffset` | Last update timestamp |

### `cashier_payments`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `SubscriptionId` | `bigint?` | Optional FK to subscription |
| `MolliePaymentId` | `varchar(255)` UNIQUE | Mollie payment ID |
| `Status` | `varchar(50)` | Mollie payment status |
| `Currency` | `varchar(3)` | ISO 4217 currency code |
| `Amount` | `decimal(18,4)` | Payment amount |
| `AmountNet` | `decimal(18,4)?` | Net part of `Amount` for a priced cycle payment; null for a mandate check or one-off charge (0.6.0) |
| `TaxRatePercent` | `decimal(18,4)?` | Tax rate the payment was charged at (0.6.0) |
| `CreditNet` | `decimal(18,4)` | Net credit an upgrade offset against this cycle, an invoice line of its own (0.6.0) |
| `SettlesPaymentId` | `bigint?` | For a payment made through `PayOutstandingAsync`: the failed cycle payment it settles (0.6.0) |
| `MollieMandateId` | `varchar(255)?` | Associated mandate ID |
| `Method` | `varchar(50)?` | Payment method used |
| `PaidAt` | `datetimeoffset?` | When payment was confirmed |
| `FailedAt` | `datetimeoffset?` | When payment failed |
| `CreatedAt` | `datetimeoffset` | Record creation timestamp |
| `UpdatedAt` | `datetimeoffset` | Last update timestamp |

### `cashier_order_items`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `SubscriptionId` | `bigint` | FK to subscription |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `Description` | `varchar(255)` | Line item description |
| `Currency` | `varchar(3)` | ISO 4217 currency code |
| `OrderId` | `bigint?` | FK to the parent order. Null on every item the `Managed` engine schedules -- nothing groups items into an order yet, see [Roadmap](#roadmap). |
| `UnitPrice` | `decimal(18,4)` | Price per unit |
| `Quantity` | `int` | Number of units |
| `TaxPercentage` | `decimal(18,4)` | Tax rate (e.g. `19.0`) |
| `Discount` | `decimal(18,4)` | What was actually subtracted when the item was charged, so the amount reconciles from the row: `UnitPrice * Quantity - Discount`. Written by the `Managed` engine on charge; **0 on an unprocessed item means "not charged yet", not "no discount"**. Wired in 0.5.0 -- before that the column existed and nothing read or wrote it. |
| `Metadata` | `text?` | The JSON sent with every charge created from this item. This is what carries a subscription's metadata into its **later** cycles; before 0.5.0 it reached the first payment only. Written from `WithMetadata()`, inherited by the next item each cycle. |
| `MolliePaymentId` | `varchar(255)?` | Associated Mollie payment |
| `MolliePaymentStatus` | `varchar(50)?` | Payment status |
| `ProcessAt` | `datetimeoffset?` | When the item is **due** -- what the `Managed` engine's timer selects on |
| `ProcessedAt` | `datetimeoffset?` | When item was processed |
| `CreatedAt` | `datetimeoffset` | Record creation timestamp |
| `UpdatedAt` | `datetimeoffset` | Last update timestamp |

### `cashier_orders`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `Number` | `varchar(255)` | Order number |
| `MolliePaymentId` | `varchar(255)?` | Mollie payment ID |
| `MolliePaymentStatus` | `varchar(50)?` | Status of the associated Mollie payment (`paid`, `open`, `failed`) |
| `Currency` | `varchar(3)` | ISO 4217 currency code |
| `Total` | `decimal(18,4)` | Order total |

### `cashier_credits`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `Currency` | `varchar(3)` | ISO 4217 currency code |
| `Balance` | `decimal(18,4)` | Current credit balance |

### `cashier_refunds`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `PaymentId` | `bigint` | FK to payment |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `MollieRefundId` | `varchar(255)` UNIQUE | Mollie refund ID |
| `Amount` | `decimal(18,4)` | Refund amount |
| `Currency` | `varchar(3)` | ISO 4217 currency code |
| `Status` | `varchar(50)` | Refund status |

### `cashier_refund_requests`

Unique on (`PaymentId`, `KeyHash`) and on `Reference`. Open while `MollieRefundId` is null.

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `PaymentId` | `bigint` | The local payment |
| `IdempotencyKey` | `varchar(255)` | The caller's key |
| `KeyHash` | `varchar(64)` | SHA-256 of the key |
| `Reference` | `varchar(32)` | Refund metadata at Mollie |
| `Amount` | `decimal(18,4)` | Gross amount |
| `Currency` | `varchar(3)` | ISO 4217 currency code |
| `Description` | `varchar(500)` | Sent to Mollie |
| `MollieRefundId` | `varchar(255)` | Mollie refund ID once known |
| `SentAt` | `timestamp` | Last attempt to send |
| `ReportedAt` | `timestamp` | When `RefundUnresolved` was raised |
| `CreatedAt`, `UpdatedAt` | `timestamp` | Row times |
| `RowVersion` | `int` | Concurrency token |

### `cashier_redeemed_coupons`

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID |
| `OwnerId` | `TKey` | Foreign key to your user model |
| `Code` | `varchar(255)` | Coupon code |
| `SubscriptionName` | `varchar(255)` | Associated subscription |
| `TimesLeft` | `int?` | Remaining redemptions |

### `cashier_outbox_events`

New after 0.6.0-beta.9: a new table, nothing else changes, so the migration only adds it. Without
it the webhook logs an error and dispatches its events directly, as with the outbox off (no retry),
and the background job logs an error each minute. Migrate, or set `CashierMollie:Outbox:Enabled`
to `false` until you have.

| Column | Type | Description |
|--------|------|-------------|
| `Id` | `bigint` PK | Auto-increment ID, also the delivery order |
| `EventType` | `varchar(255)` | Event type in `CashierMollie.Events` |
| `Payload` | `text` | The event as JSON |
| `DedupKey` | `varchar(200)` unique | What makes the event unique |
| `Attempts` | `int` | Failed dispatches |
| `LastError` | `varchar(2000)?` | Last failure |
| `LockedUntil` | `timestamptz?` | Not picked up before this time |
| `DispatchedAt` | `timestamptz?` | When the dispatch went through (indexed) |
| `RowVersion` | `bigint` | Concurrency token |

Dispatched rows are deleted `Outbox:RetentionDays` (default 30) days after their dispatch, checked
about once an hour by the background job (or call `OutboxService.PurgeAsync` from your own
scheduler). Rows not dispatched, waiting or given up, are never deleted. `null` keeps every row.
A deleted row no longer guards its `DedupKey`: the same event arriving after that is dispatched
again, so keep the retention longer than Mollie keeps retrying a webhook.
`Payload` holds the event's entities (owner id, Mollie payment, mandate and customer ids), so an
owner's data erasure covers this table too. `LastError` holds the failing exception's type and
message, which come from your handler.

## API Reference

### `ICashierService<TKey>`

The main entry point for all subscription operations.

```csharp
public interface ICashierService<TKey> where TKey : IEquatable<TKey>
{
    // Subscription lifecycle
    ISubscriptionBuilder<TKey> NewSubscription(IBillable<TKey> owner, string name, string plan);
    Task CancelAsync(IBillable<TKey> owner, string name, CancellationToken ct = default);
    Task CancelImmediatelyAsync(IBillable<TKey> owner, string name, CancellationToken ct = default);
    Task ResumeAsync(IBillable<TKey> owner, string name, CancellationToken ct = default);
    Task<Subscription<TKey>> SwapAsync(IBillable<TKey> owner, string name, string newPlan, ...);
    Task<UpgradeResult<TKey>> UpgradeAsync(IBillable<TKey> owner, string name, string newPlan,
        IReadOnlyCollection<Subscription<TKey>> replaces, UpgradeOptions? options = null, ...);
    Task<int> RepriceAsync(TKey ownerId, CancellationToken ct = default);

    // Payment default and termination for good cause (MollieNative, 0.6.0)
    Task<IReadOnlyList<Payment<TKey>>> GetOutstandingPaymentsAsync(IBillable<TKey> owner, string name, ...);
    Task<OutstandingPaymentResult> PayOutstandingAsync(IBillable<TKey> owner, string name, ...);
    Task<EarlyEndResult> CancelImmediatelyWithRefundAsync(IBillable<TKey> owner, string name, ...);

    // Status checks
    Task<bool> IsSubscribedAsync(IBillable<TKey> owner, string name, ...);
    Task<bool> OnGracePeriodAsync(IBillable<TKey> owner, string name, ...);
    Task<bool> OnTrialAsync(IBillable<TKey> owner, string name, ...);
    Task<bool> IsCancelledAsync(IBillable<TKey> owner, string name, ...);

    // Retrieve subscriptions
    Task<Subscription<TKey>?> GetSubscriptionAsync(IBillable<TKey> owner, string name, ...);
    Task<List<Subscription<TKey>>> GetSubscriptionsAsync(IBillable<TKey> owner, ...);

    // Quantity management
    Task<Subscription<TKey>> UpdateQuantityAsync(IBillable<TKey> owner, string name, int quantity, ...);
    Task<Subscription<TKey>> IncrementQuantityAsync(IBillable<TKey> owner, string name, int count = 1, ...);
    Task<Subscription<TKey>> DecrementQuantityAsync(IBillable<TKey> owner, string name, int count = 1, ...);

    // Customer management
    Task<string> GetOrCreateMollieCustomerAsync(IBillable<TKey> owner, ...);
    Task UpdateMollieCustomerAsync(IBillable<TKey> owner, ...);

    // One-off charges
    IChargeBuilder<TKey> NewCharge(IBillable<TKey> owner, decimal amount, string idempotencyKey);

    // Payment method & mandate
    Task<PaymentMethodUpdateResult> UpdatePaymentMethodAsync(IBillable<TKey> owner, ...);
    Task<bool> HasValidMandateAsync(IBillable<TKey> owner, ...);
    Task RevokeMandateAsync(IBillable<TKey> owner, ...);
}
```

### `ISubscriptionBuilder<TKey>`

Fluent builder for creating subscriptions with optional configuration.

```csharp
public interface ISubscriptionBuilder<TKey> where TKey : IEquatable<TKey>
{
    ISubscriptionBuilder<TKey> WithCoupon(string coupon);   // validated + redeemed; reduces the
                                                           // charge on Managed only
    ISubscriptionBuilder<TKey> TrialDays(int days);
    ISubscriptionBuilder<TKey> WithProration();             // THROWS: use UpgradeAsync
    ISubscriptionBuilder<TKey> WithMandateOnly();
    ISubscriptionBuilder<TKey> WithMetadata(Dictionary<string, string> metadata);  // sent to Mollie
                                                           // with the FIRST payment
    Task<SubscriptionResult<TKey>> CreateAsync(CancellationToken ct = default);
}
```

### `Subscription<TKey>` model

The subscription entity with computed status methods:

```csharp
subscription.IsActive();      // Active and not ended
subscription.IsCancelled();   // Has an end date set
subscription.OnGracePeriod(); // Cancelled but end date is in the future
subscription.OnTrial();       // Trial period is active
subscription.IsEnded();       // End date has passed
```

## Configuration Reference

All settings are bound from the `CashierMollie` section in your configuration:

| Key | Type | Default | Description |
|-----|------|---------|-------------|
| `Currency` | `string` | `"EUR"` | Default currency for payments ([ISO 4217](https://en.wikipedia.org/wiki/ISO_4217)) |
| `WebhookPath` | `string` | `"/cashier/webhook"` | **Local path the middleware matches.** Must correspond to the path component of `WebhookUrl`. |
| `WebhookUrl` | `string` | `""` (falls back to `WebhookPath`) | **Absolute URL sent to Mollie** for payment callbacks, e.g. `"https://yourdomain.com/cashier/webhook"`. Mollie requires an absolute HTTPS URL -- leaving this empty sends the relative `WebhookPath` instead, which fails once real payments start. |
| `FirstPaymentRedirectUrl` | `string` | `"/billing/success"` | URL to redirect after the first payment / mandate authorization |
| `GracePeriodDays` | `int` | `30` | Number of days a cancelled **unpriced** subscription remains accessible. A priced one ends with its paid cycle |
| `Interval` | `BillingInterval` | `Month` | `Month`: a calendar month, sent to Mollie as `"1 month"`. `Days`: `CycleDays` days (0.6.0) |
| `CycleDays` | `int` | `30` | Cycle length when `Interval` is `Days`, sent as `"{CycleDays} days"`; ignored for months (0.6.0) |
| `DefaultTaxRatePercent` | `decimal` | `0` | Tax rate the default `ConfigPlanPriceResolver` uses for a plan under `CashierMollie:Plans` without its own `TaxRatePercent` (0.6.0) |
| `BillingEngine` | `string` | `"MollieNative"` | Billing strategy: `"MollieNative"` or `"Managed"` |
| `ProcessingInterval` | `TimeSpan` | `"01:00:00"` | Interval between Managed engine processing runs |
| `ChargeLookupMaxAttempts` | `int` | `24` | Managed engine: failed lookups in a row for an interrupted charge before `ChargeLookupFailed` is dispatched |
| `OrderNumberFormat` | `string` | `"ORD-{0:D6}"` | Format for `Order.Number`, `{0}` being the order ID. Read since 0.5.0, when the `Managed` engine began writing order headers. A value that is not a usable format string, or one longer than the 50-character column, leaves the number null and logs it rather than failing a billing run. Set it empty to omit order numbers. |
| `PaymentMethodUpdateAmount` | `decimal(18,4)` | `0.01` | Amount for payment method update verification |
| `Dunning:Enabled` | `bool` | `false` | Runs the dunning job (both engines; Managed since 0.6.0-beta.8). See [Dunning](#dunning-mollienative) |
| `Dunning:GraceDays` | `int` | `7` | Days a `past_due` subscription keeps access (`HasAccess`); applies even with the job off |
| `Dunning:ReminderDays` | `int[]` | `[3, 7]` | Days after `PastDueSince` on which `DunningReminderDue` is dispatched |
| `Dunning:CancelAfterDays` | `int` | `14` | Day on which the subscription is cancelled (at Mollie on MollieNative, locally on Managed) |
| `Dunning:CheckInterval` | `TimeSpan` | `"01:00:00"` | How often the dunning job runs |
| `SubscriptionSync:Enabled` | `bool` | `false` | Asks Mollie for the status of every active subscription (`MollieNative` only). See [Subscriptions Mollie stops by itself](#subscriptions-mollie-stops-by-itself) |
| `SubscriptionSync:CheckInterval` | `TimeSpan` | `"1.00:00:00"` | How often that job runs |
| `RefundRecovery:Enabled` | `bool` | `true` | Finishes refunds left open by a crash or a lost answer. See [Refunds](#refunds) |
| `RefundRecovery:CheckInterval` | `TimeSpan` | `"00:05:00"` | How often that job runs |
| `PaymentMethodUpdateRedirectUrl` | `string` | `"/billing/payment-method-updated"` | Redirect URL after payment method update |

The clock of the library is the registered `TimeProvider` (default `TimeProvider.System`): billing
cycles, trials, grace periods, cancellations, refund requests, the dunning schedule, `HasAccess`
and the event outbox. Register a `FakeTimeProvider` in tests to move through them without
backdating rows, and give the fake Mollie the same one
(`services.AddFakeMollie(new FakeMollieClient { Time = clock })`), because dates Mollie reports are
compared with it. Register the fake in the test host only; everything in that container that takes
a `TimeProvider` follows it.

Some things stay on the system clock: the `CreatedAt`/`UpdatedAt` row timestamps (except
`CreatedAt` of payments, refund requests and recorded events, which the schedules read) and the age
of a registration claim, which is measured against `UpdatedAt`. `Subscription.IsActive()`,
`OnGracePeriod()`, `OnTrial()` and `IsEnded()` cannot see your container: without an argument they
use the system clock, so pass `clock.GetUtcNow()` to them, or ask `ICashierService`.

## Roadmap

CashierMollie covers the full subscription lifecycle, dual billing engines, coupons, credits, refunds, charges, and more. The following features are planned for future releases:

- [x] **Subscription lifecycle** -- create, cancel, resume, swap with grace periods and trials
- [x] **Webhook subscription activation** -- activate pending subscriptions after successful first payment
- [x] **Dual billing engine** -- MollieNative and Managed with background processing
- [x] **Coupon / discount system** -- validation and redemption on create, and the discount applied to every recurring charge on the `Managed` engine until the coupon's cycles are spent. On `MollieNative` the redemption is recorded and reduces nothing, because that engine makes no recurring charge
- [x] **Quantity management** -- increment, decrement, and update subscription quantities
- [x] **Credit / balance system** -- per-user account credit management
- [x] **One-off charges** -- single payments with fluent builder
- [x] **Refund system** -- partial and complete refunds via Mollie
- [x] **Payment method update** -- flow for customers to change their payment method
- [x] **Mandate management** -- check validity and revoke mandates
- [x] **Chargeback handling** -- tracking and events for chargebacks
- [ ] **Invoices** -- create them in your `OrderPaymentPaid<TKey>` handler
- [x] **Order model** -- orders and order items; order headers are written by one-off charges and by the `Managed` engine
- [x] **Upgrade with credit** -- `UpgradeAsync` credits the unused days of replaced subscriptions and refunds a surplus (`MollieNative`, 0.6.0). The `Prorate` flag itself still throws
- [ ] **Invoice generation** -- built-in HTML/PDF invoice renderer
- [x] **Plan pricing resolution** -- `IPlanPriceResolver<TKey>`, configurable by default, for `MollieNative` (0.6.0). `Managed` still charges what the consumer puts on the order item
- [x] **Recurring billing on `MollieNative`** -- priced subscriptions are registered at Mollie and charged every cycle (0.6.0). Up to 0.5.0 nothing recurring was charged
- [x] **Metadata on recurring charges** -- on `Managed`, a subscription's metadata is stored on its order items and sent with every cycle charge, together with the reserved key `cashier_order_item` (`ManagedBillingEngine<TKey>.ChargeMetadataKey`), the item's reference that a pass after a crash uses to find an existing charge at Mollie. On `MollieNative` only the first payment takes it
- [ ] **Proration** -- rejected, by decision: `WithProration()` and `SwapOptions.Prorate` throw `NotSupportedException`. Use `UpgradeAsync` for an immediate change with credit
- [x] **Payment default on `MollieNative`** -- a failed cycle locks the subscription (`past_due`), `PayOutstandingAsync` settles it with a new mandate (0.6.0)
- [x] **Dunning on `MollieNative`** -- reminders, an access grace period and cancellation at Mollie, no automatic re-debit (0.6.0, off by default)
- [x] **Dunning on `Managed`** -- charges recorded as payments, `past_due` on failure, `PayOutstandingAsync`, no more unlimited retries (0.6.0-beta.8)

## Testing your integration

The namespace `CashierMollie.Testing` provides `FakeMollieClient`, an in-memory Mollie. It ships
in the `CashierMollie` package itself, with no extra dependency. It keeps customers, mandates, payments, subscriptions and refunds, and it
refuses what Mollie refuses: a recurring charge without a valid mandate, a refund above what was
paid, a second active subscription with the same description, and a relative webhook URL.

```csharp
// in your test host, after AddCashierMollie:
var mollie = services.AddFakeMollie();

// what the customer and Mollie would do:
mollie.SetPaymentStatus(paymentId, "paid");                 // checkout paid; a first payment creates a mandate
var cycle = mollie.ChargeSubscription(mollieSubscriptionId); // Mollie's charge on the next payment date
var failed = mollie.ChargeSubscription(mollieSubscriptionId, "failed");

// the fake does not call your webhook -- you do, as Mollie would:
await webhookService.HandlePaymentAsync(cycle.Id);
```

`Payments`, `Subscriptions` and `Refunds` expose what reached the fake, so you can assert on the
amounts. `tests/CashierMollie.Tests/Testing/FakeMollieFlowTests.cs` walks through checkout,
downgrade, upgrade with credit, payment default and the early end with refund.

## Contributing

Contributions are welcome! Here's how to get started:

1. **Open an issue** first to discuss your idea or bug report
2. **Fork** the repository and create a feature branch
3. **Write tests** for any new functionality
4. **Follow** [Conventional Commits](https://www.conventionalcommits.org/) for commit messages
5. **Submit** a pull request

```bash
# Clone and build
git clone https://github.com/TheOlymp/cashier-mollie-dotnet.git
cd cashier-mollie-dotnet
dotnet build

# Run tests
dotnet test
```

## Credits

- **[Sander van Hooft](https://github.com/sandervanhooft)** and the Laravel/Mollie community -- for creating and maintaining [laravel-cashier-mollie](https://github.com/mollie/laravel-cashier-mollie), the inspiration and reference implementation for this project
- **[Mollie](https://www.mollie.com)** -- for their excellent payment platform and API
- **[the Olymp (Robin Parker)](https://github.com/theolymp)** -- rights holder, creator and maintainer of this .NET port

## License

CashierMollie for .NET is open-sourced software licensed under the [MIT License](LICENSE).
