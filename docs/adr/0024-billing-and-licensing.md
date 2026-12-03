# ADR 0024 — Billing, entitlements and fallback-version licensing

Status: Proposed. All prices and limits are configuration, never code constants.

## Model (initial values, editable)
* **Base plan** $5/mo: the popular features. **Add-ons** at $10 / $25 / $50 tiers, each unlocking named features or integrations.
* **Provider connectivity is always billed** (minimum $5/mo per connected user while linked). Users always keep and can
  export their data; without an active connectivity entitlement provider sync pauses (stale data, nothing lost).
* **Fallback-version licence (JetBrains-style).** Every paid month accrues. A licence stores the `feature_train` in effect
  when the continuous-subscription period began, plus the trains released during paid time. Cancel or lapse and the user
  keeps the features of the highest train their paid history covers; bugfix/security releases are always free.
  Re-subscribing resumes access to newer trains. Gate: `Entitlement.Allows(featureKey, appReleaseTrain)`.
* **Cost basis is data.** `ProviderCostPlan { name, monthlyBase, includedActiveUsers, perAdditionalUser }`
  (Quiltt today: $100 / 50 MAU / $2). A margin report compares revenue with provider cost per month so prices can be revisited.

## Decisions
* Processor: **Stripe** (Stripe.NET, MIT; Checkout + Customer Portal + webhooks) behind `IBillingProvider`. A
  merchant-of-record (Paddle/Lemon Squeezy) is the alternative for sales-tax handling; swapping is an adapter change.
* Tables live in the directory store (ADR 0023), not the ledger: `plans`, `plan_features`, `addons`, `subscriptions`,
  `licences`, `billing_events` (idempotent webhook log), `provider_cost_plans`, `usage_snapshots`.
* One `IEntitlementService` used by endpoints and UI. Features declare a `FeatureKey` and `IntroducedInTrain`; an
  architecture test fails if a gated endpoint lacks `[RequiresFeature]`.
* Webhooks: signature-verified, idempotent by event id, tenant resolved by customer-id lookup only.
* Self-host/AGPL installs: `Billing:Mode=Disabled` (default) means all features on, so existing installs are unchanged.

## Open product decisions (configurable; defaults chosen, owner to confirm)
* Is the $5 connectivity charge on top of the $5 base plan or included? Default: **separate line item** (`Billing:Connectivity:Included=false`).
* Fallback rule: JetBrains requires 12 continuous paid months; default here is **monthly accrual**, one train per 12 paid
  months (`Billing:Licence:AccrualMode = Monthly|ContinuousYear`).

The owner has since answered these (continuous year; connectivity included in the base package and also sold solo; Stripe Tax); see [the owner decisions addendum](0024-owner-decisions-addendum.md).

## Phasing
B1 entitlement domain + config + `[RequiresFeature]` + tests (disabled by default). B2 Stripe adapter, checkout, portal,
webhooks. B3 connectivity metering, sync gating, cost-plan/margin report. B4 fallback-version licence logic + admin UI.

## Operator setup

Stripe keys, price ids, the webhook signing secret and the Billing mode are configured and verified (read-only) from the operator setup wizard, which keeps test mode the default and requires an explicit confirmation for live keys: see [setup-wizard.md](../self-hosting/setup-wizard.md). The wizard stores the values and applies them to the API at startup.
