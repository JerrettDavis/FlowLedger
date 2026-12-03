# Billing (Stripe)

Billing is **off by default**. With `Billing:Mode=Disabled` (the default) every feature is on, no billing route exists, nothing is stored and nothing calls Stripe, so existing installs are unchanged. This page is for operators who turn billing on (ADR 0024, phase B2).

Billing state lives in the **tenant directory store** (ADR 0023), never in the ledger database. Turning billing on therefore also needs `TenantProtection:Directory=true` and a directory connection string. The host refuses to start if either is missing.

> **Guided setup:** the household owner can enter and verify all of this from **Setup** (/setup, Stripe step), which keeps test mode the default, requires a typed confirmation for live keys and only lets Billing:Mode become Enabled once it is ready. See [setup-wizard.md](setup-wizard.md).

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

## Not in this phase

Connectivity metering and sync gating (B3), the cost and margin report (B3) and the licence admin UI (B4). Taxes: Stripe Tax or a merchant of record is a separate decision (ADR 0024).
