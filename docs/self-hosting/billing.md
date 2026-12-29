# Billing (Stripe)

Billing is **off by default**. With `Billing:Mode=Disabled` (the default) every feature is on, no billing route exists, nothing is stored and nothing calls Stripe, so existing installs are unchanged. This page is for operators who turn billing on (ADR 0024, phase B2).

Billing state lives in the **tenant directory store** (ADR 0023), never in the ledger database. Turning billing on therefore also needs `TenantProtection:Directory=true` and a directory connection string. The host refuses to start if either is missing.

> **Guided setup:** the household owner can enter and verify all of this from **Setup** (/setup, Stripe step), which keeps test mode the default, requires a typed confirmation for live keys and only lets Billing:Mode become Enabled once it is ready. See [setup-wizard.md](setup-wizard.md).

## What it does

- **Checkout**: `POST /api/billing/checkout` (signed-in users) creates a Stripe-hosted Checkout session for the base plan, the chosen add-ons and connectivity, and returns `{ "url": ... }` to redirect to. Card details never reach FlowLedger.
- **Customer Portal**: `POST /api/billing/portal` (signed-in users) returns a Stripe-hosted page to change the payment method or the plan, or to cancel.
- **Webhook**: `POST /api/billing/stripe/webhook` (anonymous, authenticated only by the Stripe signature) turns Stripe events into stored paid periods.

Each paid invoice becomes a paid period `[start, end)`. Those periods, plus the add-ons on the subscription, feed the fallback-version licence rule from phase B1: while a period covers now every release is allowed; after a lapse the tenant keeps the features of the highest release train its paid history covers; resubscribing reopens newer trains. Provider sync needs a licence that is active now (see Sync gating below).

## Configuration

All prices come from configuration, never from code. The shipped `appsettings.json` has the structure with null ids.

| Setting | Notes |
| --- | --- |
| `Billing:Mode` | `Disabled` (default) or `Enabled`. |
| `Billing:Stripe:SecretKey` | `sk_test_...` while testing, a live or restricted key in production. **Secret.** |
| `Billing:Stripe:WebhookSecret` | The endpoint signing secret, `whsec_...`. **Secret.** |
| `Billing:Stripe:SuccessUrl`, `CancelUrl`, `PortalReturnUrl` | Absolute http(s) URLs Stripe sends the browser back to. Fixed in config; a request cannot choose them. |
| `Billing:Stripe:WebhookToleranceSeconds` | Replay window for the signed timestamp, 300 by default (1 to 3600). |
| `Billing:Stripe:AutomaticTax` | `true` by default (Stripe Tax is the sales-tax decision, #309). When `true`, Checkout sets `automatic_tax[enabled]=true`, collects the billing address and saves it to the existing customer (`customer_update[address]=auto`) so Stripe Tax can compute sales tax / VAT. See Sales tax below. |
| `Billing:BasePlan:PriceId`, `Features[]` | The recurring Stripe Price for the base plan, and the feature keys it grants. |
| `Billing:AddOns:N:PriceId`, `Features[]` | One Price per add-on (`tax` by default) and the feature keys it grants. |
| `Billing:Packages:N` | `Id`, `Name`, `MonthlyPrice`, `PriceId`, `Standalone`, `IncludesConnectivity`, `Features[]`, `IncludesAddOns[]`. See Packages below. |
| `Billing:Connectivity:PriceId` | Not needed by default: the $5 connectivity charge is included in the $5 base plan (#309), so there is no separate connectivity line item. Only needed if you opt back into `Included=false` or `Standalone=true`. |
| `Billing:Connectivity:Included` | `true` (shipped): the base plan includes connectivity, so a base subscriber needs no connectivity line. |
| `Billing:Connectivity:Standalone` | `false` (shipped, #309): connectivity is not sold on its own; it comes with the base plan or a package that includes it. |
| `Billing:Licence:AccrualMode` | `Monthly` (shipped, #309): every 12 whole paid months (`MonthsPerTrain`) earn one more release train, runs add together. `ContinuousYear` (JetBrains style, unbroken runs only) is available. A lapsed licence keeps its add-ons (pinned by a test). |
| `TenantProtection:Directory`, `ConnectionStrings:directory`, `TenantProtection:DirectoryKey` | Required: the directory store holds the billing tables. |

Every Price id (base plan, add-ons, packages, connectivity) must be distinct. Keep the two secrets out of `appsettings.json`: use user-secrets, environment variables (`Billing__Stripe__SecretKey`) or a secret file. They are never logged.

The `MonthlyPrice` values in configuration describe your catalogue (and drive the margin report); what Stripe actually charges is the Price you create in the dashboard, so keep the two in step.

## Packages and pricing (#309)

Which feature belongs to which plan is configuration, not code: the code only knows each feature key and the release train that introduced it. The shipped face-value defaults are an interpretation of the owner's answers, kept as plain config so they can be changed without a release (ADR 0024 addendum lists what still needs the owner's confirmation):

| Item | Price | Grants |
| --- | --- | --- |
| Base plan | $5 / month | dashboard, money, plan, analyze, organize and the base integrations (`core.*`, `integrations.base`), plus connectivity (`Connectivity:Included=true`). |
| Tax add-on `tax` | $5 / month | `tax.estimator` (every `/api/tax` route). Not part of the base plan. |
| Connectivity, solo | $5 / month | Provider sync only, bought without the base plan (`Connectivity:Standalone=true`). |
| Package `business` | about $10 / month | `business.accounts` and, via `IncludesAddOns`, tax. `Standalone=false`: extends the base plan, so checkout also bills the base plan line. |
| Package `premium` ("Base Premium") | $8 / month | The base features, tax and connectivity. `Standalone=true`: replaces the base plan, no base line. |

Checkout takes `{ "addOns": [...], "packages": [...], "includeConnectivity": true, "includeBasePlan": true }`. A standalone package suppresses the base line; a package with `Standalone=false` always adds it; an add-on a package includes is not billed twice; connectivity is added only when nothing selected includes it. Choosing nothing returns 400. With `includeBasePlan=false` you can buy tax alone or solo connectivity (when `Connectivity:Standalone=true`).

A connectivity-only or package-only subscription still creates paid periods (every paid invoice does), so a solo-connectivity subscriber can sync; the subscription record remembers whether the base plan is on it, and base-plan features are granted only when it is.

## Sales tax (Stripe Tax)

`Billing:Stripe:AutomaticTax` is `true` by default, so Checkout always asks Stripe to compute tax (Stripe is the seller of record for tax calculation; registration and remittance stay with you). **Tax registration is a manual owner step**: until Stripe Tax is enabled and registrations exist, set `Billing:Stripe:AutomaticTax=false` or Checkout is rejected. Because Checkout is created for an existing Customer, Stripe cannot infer an address: the session therefore also asks for the billing address (`billing_address_collection=required`) and writes it back to the customer (`customer_update[address]=auto`); without that Stripe rejects the session. **Operator items in the Stripe dashboard before turning it on:** enable Stripe Tax, set the business origin (head office) address, add tax registrations for each jurisdiction where you must collect, and give each product a tax code (Stripe Tax settings). Prices should be tax-exclusive. Test it in test mode first.

## Stripe dashboard setup (owner)

> **Skip the clicking:** on the Setup page's Stripe step, **Create in Stripe for me** does steps 2 to 6 below from your catalogue (products, monthly prices, the webhook endpoint with its signing secret captured, the portal configuration), dry run first and safe to repeat. See [setup-wizard.md](setup-wizard.md). Stripe Tax and account activation remain yours.

Use **test mode** until you have run through this end to end.

1. Create a Product for the base plan with a recurring monthly Price; copy its `price_...` id into `Billing:BasePlan:PriceId`.
2. Create one Product and monthly Price per add-on, per package and for connectivity; copy each id into `Billing:AddOns:N:PriceId`, `Billing:Packages:N:PriceId` and `Billing:Connectivity:PriceId`.
3. Developers, API keys: copy the secret key into `Billing:Stripe:SecretKey` (a restricted key needs write on Customers, Checkout Sessions and Customer Portal Sessions).
4. Settings, Billing, Customer portal: activate it and choose what customers may do (update payment method, cancel, switch plans).
5. Developers, Webhooks, add an endpoint at `https://<your-host>/api/billing/stripe/webhook` and subscribe it to exactly these events: `checkout.session.completed`, `customer.subscription.created`, `customer.subscription.updated`, `customer.subscription.deleted`, `invoice.paid`, `invoice.payment_failed`. Copy the signing secret (`whsec_...`) into `Billing:Stripe:WebhookSecret`.
6. Set `Billing:Mode=Enabled` and restart. A missing or inconsistent setting stops startup with a message naming the setting.
7. Try it with the Stripe CLI against test mode: `stripe listen --forward-to https://localhost:<port>/api/billing/stripe/webhook`, then complete a Checkout with the test card `4242 4242 4242 4242`. The signing secret the CLI prints is different from the dashboard's; use it only for local testing.

## Behaviour worth knowing

- **Tenant attribution.** A webhook is tied to a tenant only through the stored Stripe customer id (created when the user first starts Checkout). Metadata and client reference ids in the payload are ignored. Events for an unknown customer are acknowledged with no effect.
- **Idempotent.** Each event id is recorded once in `billing_events`; a redelivery returns 200 and changes nothing. A database failure returns 500 so Stripe retries.
- **Replay and forgery.** The signature is verified over the exact body bytes with a constant-time comparison and the timestamp must be within the tolerance. Failures return 401 and spend a small per-IP budget (then 429); the route is also rate limited.
- **Out of order.** An older subscription update never overwrites newer state; a late invoice cannot extend a subscription that has already ended.
- **Tenant not in the directory.** Checkout answers 409 until the tenant exists in the directory (run `--directory-populate`).
- **Lapse.** A cancelled or unpaid subscription simply stops producing paid periods. Data is never deleted; the tenant keeps what the fallback rule covers, and provider sync pauses until a licence is active again.

## Subscription page (phase B4)

Signed-in users get **Subscription** under Settings at `/account/subscription` showing their plan, add-ons, connectivity, paid-through date, release-train coverage and which features they can use, with **Subscribe** (checkout) and **Change plan / Manage billing** (portal) buttons and clear lapsed messaging ("your data stays yours; export is always available", with a link to Data & Backups for the household owner).

- **Both processes need the switch.** The API reads `Billing:Mode`. The Web app reads the same key (`Billing__Mode=Enabled` on the web host) to show the nav entry and page; with it off (the default) the nav entry is absent, the page only says billing is off, and the Web app never calls the billing API. A mismatch is safe: if only the Web host has it on and the API has not, the page shows a "not available" message.
- **`GET /api/billing/status`** (signed-in, rate limited, mapped only when billing is Enabled) returns the data above for the caller's own tenant. It carries no Stripe customer, subscription or price ids and no secrets. `state` is `never`, `active` or `lapsed`; `paidThrough` is the first instant no longer paid; `coveredTrain` is the newest feature release the licence covers (the app's own train while active); `connectivity.syncAllowed` is the same answer the sync gate gives, with a `reason` when it is false; each feature lists `introducedInTrain`, `allowed` and a `reason` when denied.
- **No grace period.** The fallback-version rule is the grace: a lapsed licence keeps everything up to `coveredTrain`.
- **Changing a plan** for an existing subscriber goes through the Customer Portal (checkout answers 409 while a subscription exists; the page then opens the portal for you).
- **402 on linking a bank.** When a tenant without an active connectivity subscription tries to link a bank, the API answers `402` (`code: "subscription_required"`, phase B3) and the web app shows an explanation with an **Open Subscription** button instead of a generic failure.

## Sync gating (B3)

With billing Enabled, provider sync runs for a tenant only while its connectivity entitlement is active: a paid period covers now and, the subscription carries connectivity (the base plan when `Billing:Connectivity:Included=true`, a package with `IncludesConnectivity`, or the standalone connectivity Price). This is the same rule as `IEntitlementService.AllowsProviderSync`, evaluated per tenant so the Worker and webhook jobs can ask it too. Only provider calls are gated; existing data stays fully readable and exportable. The free Simulated demo connector is never paused.

For a paused tenant:

- **Scheduled and webhook-triggered syncs** are skipped before anything else runs: no provider call, no call-budget spend, no cursor or outbox write. The Worker logs `tenant ... skipped: paused: connectivity subscription inactive`.
- **Webhooks** are acknowledged with `202` and `{ "ignored": "paused: connectivity subscription inactive" }` so the provider does not retry, but no sync job is queued.
- **Manual sync** (`POST /api/sync`) answers `200` with `paused: true` and `pausedReason` (counts are zero). It is a status, not an error.
- **Status** is visible in `GET /api/sync/status` (`paused`, `pausedReason`) and `GET /api/integrations/connectors` (`syncPaused`, `syncPausedReason`, and `syncPaused` per connector). The web app stops auto-syncing and shows the reason.
- **Linking a new bank** (`POST /api/integrations/quiltt/session`, `POST /api/integrations/mx/connect-token`) answers `402` with a ProblemDetails body carrying `code: "subscription_required"`, `checkoutRoute: "/api/billing/checkout"` and the reason, so a client can offer a link to checkout.

The decision follows the stored licence within about 30 seconds (the licence cache), so a webhook that starts or ends a subscription takes effect on the next sync after that. Resubscribing resumes sync on the next scheduled run or manual sync. With `Billing:Mode=Disabled` none of this exists: the gate is open and every response is unchanged.

## Metering (B3)

A tenant counts as an **active user** of a provider in a calendar month (UTC) when at least one sync through that connector succeeded in it. The count is written to `directory.usage_snapshots` (`tenant_ref`, `provider`, `month`, `first_active_utc`), one row per tenant, provider and month, by an idempotent `INSERT ... ON CONFLICT DO NOTHING`. `tenant_ref` is the opaque directory reference; no ledger tenant id, name or email is stored. Demo connectors and failed syncs are not metered, and a metering failure never fails a sync. Apply the migration with the usual directory migration (`--migrate`).

## Margin report (B3)

`GET /api/billing/margin?from=2026-01&to=2026-12` (household owner only; other tenants get `403`; mapped only while billing is Enabled) returns one entry per month, oldest first. `from` and `to` are `yyyy-MM` and default to the trailing 12 months (at most 36 months). Read-only; nothing is stored.

| Field | Meaning |
| --- | --- |
| `payingTenants` | Distinct tenants with a stored paid period overlapping the month. |
| `activeUsers` | Distinct tenants active on any provider that month (from `usage_snapshots`). |
| `revenue` | `base-plan holders x BasePlan.MonthlyPrice` + `activeUsers x Connectivity.MonthlyMinimum` (omitted when `Connectivity:Included=true`) + each tenant's add-ons and packages at their configured price. A planning figure at list prices, not an accounting one; add-ons use each tenant's last stored subscription. |
| `providerCost` | Sum over providers of `MonthlyBase + max(0, activeUsers - IncludedActiveUsers) x PerAdditionalUser` from `Billing:ProviderCostPlans` (matched to the provider by name, case-insensitively). A provider with no plan is listed with `planConfigured: false` and cost 0. |
| `margin`, `marginRatio` | `revenue - providerCost`, and that over revenue (null when revenue is 0). |
| `providers[].includedActiveUsers`, `providers[].capacityStatus` | The plan's included users, and `ok`, `near` (active users at or above `CapacityAlertPercent` of them, default 80, so 40 of Quiltt's 50) or `over` (more than included, so the per-user overage is billing). `Billing:ProviderCostPlans:N:CapacityAlertPercent=0` turns `near` off. Report-only; nothing is gated on it. |
| `providers[].breakEvenActiveUsers` | The fewest active users, each paying base plus connectivity, whose revenue covers that plan's bill; null when no number of users does. |

Every number comes from configuration or stored data; change a price or a cost plan and the report follows. Example, Quiltt at $100 for 50 users and $2 each beyond, base $5, connectivity $5: 49 or 50 active users cost $100, 51 cost $102, and break-even is 10 users.

## Not in this phase

The licence admin UI beyond the subscription page. Sales tax is Stripe Tax (see above); the connectivity-only revenue line in the margin report is not tracked yet.
