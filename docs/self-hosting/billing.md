# Billing (Stripe)

Billing is **off by default**. With `Billing:Mode=Disabled` (the default) every feature is on, no billing route exists, nothing is stored and nothing calls Stripe, so existing installs are unchanged. This page is for operators who turn billing on (ADR 0024, phase B2).

Billing state lives in the **tenant directory store** (ADR 0023), never in the ledger database. Turning billing on therefore also needs `TenantProtection:Directory=true` and a directory connection string. The host refuses to start if either is missing.

## What it does

- **Checkout**: `POST /api/billing/checkout` (signed-in users) creates a Stripe-hosted Checkout session for the base plan, the chosen add-ons and connectivity, and returns `{ "url": ... }` to redirect to. Card details never reach FlowLedger.
- **Customer Portal**: `POST /api/billing/portal` (signed-in users) returns a Stripe-hosted page to change the payment method or the plan, or to cancel.
- **Webhook**: `POST /api/billing/stripe/webhook` (anonymous, authenticated only by the Stripe signature) turns Stripe events into stored paid periods.

Each paid invoice becomes a paid period `[start, end)`. Those periods, plus the add-ons on the subscription, feed the fallback-version licence rule from phase B1: while a period covers now every release is allowed; after a lapse the tenant keeps the features of the highest release train its paid history covers; resubscribing reopens newer trains. Provider sync needs a licence that is active now.

## Configuration

All prices come from configuration, never from code. The shipped `appsettings.json` has the structure with null ids.

| Setting | Notes |
| --- | --- |
| `Billing:Mode` | `Disabled` (default) or `Enabled`. |
| `Billing:Stripe:SecretKey` | `sk_test_...` while testing, a live or restricted key in production. **Secret.** |
| `Billing:Stripe:WebhookSecret` | The endpoint signing secret, `whsec_...`. **Secret.** |
| `Billing:Stripe:SuccessUrl`, `CancelUrl`, `PortalReturnUrl` | Absolute http(s) URLs Stripe sends the browser back to. Fixed in config; a request cannot choose them. |
| `Billing:Stripe:WebhookToleranceSeconds` | Replay window for the signed timestamp, 300 by default (1 to 3600). |
| `Billing:BasePlan:PriceId` | The recurring Stripe Price for the base plan. |
| `Billing:AddOns:N:PriceId` | One Price per add-on (`plus`, `pro`, `max` by default). |
| `Billing:Connectivity:PriceId` | The connectivity Price. Not needed when `Billing:Connectivity:Included=true`. |
| `TenantProtection:Directory`, `ConnectionStrings:directory`, `TenantProtection:DirectoryKey` | Required: the directory store holds the billing tables. |

Every Price id must be distinct. Keep the two secrets out of `appsettings.json`: use user-secrets, environment variables (`Billing__Stripe__SecretKey`) or a secret file. They are never logged.

The `MonthlyPrice` values in configuration describe your catalogue (and drive the margin report); what Stripe actually charges is the Price you create in the dashboard, so keep the two in step.

## Stripe dashboard setup (owner)

Use **test mode** until you have run through this end to end.

1. Create a Product for the base plan with a recurring monthly Price; copy its `price_...` id into `Billing:BasePlan:PriceId`.
2. Create one Product and monthly Price per add-on and for connectivity; copy each id into `Billing:AddOns:N:PriceId` and `Billing:Connectivity:PriceId`.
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

## Not in this phase

Connectivity metering and sync gating (B3), the cost and margin report (B3) and an operator margin view in the UI (follow-up once B3 is merged). Taxes: Stripe Tax or a merchant of record is a separate decision (ADR 0024).
