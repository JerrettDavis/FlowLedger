# ADR 0024 addendum: owner product decisions (#309)

Status: Accepted as configuration defaults, with open confirmations listed below. Everything here stays default-off: `Billing:Mode=Disabled` is unchanged (every feature on, provider sync allowed, no billing route).

## The owner's answers (verbatim)

1. Licence: "JetBrains-style continuous year, add-ons kept".
2. and 3. Pricing, free text: "Tax features purely separate $5 month add-on. Connectivity $5/mo solo, but Base package $5 month includes connectivity. Base package includes dashboard, money, plan, analyze, organize, and base integrations. Tax not included in base package. Business account not in base package. But Business package includes tax and business, something like $10 month. Base premium $8 month includes tax features, etc. We can make all parametric and configurable so it's transparent and tweakable."
4. Sales tax: Stripe Tax.
5. Prod 735 rows: handled elsewhere; not part of this change.

## What was implemented

* **Licence rule.** `Billing:Licence:AccrualMode=ContinuousYear`, `MonthsPerTrain=12` is the shipped default (was `Monthly`). A lapsed licence keeps its add-ons (unchanged behaviour). Only unbroken paid runs count and runs never combine.
* **Plan membership is configuration.** `FeatureCatalogue` now holds only the feature key and `IntroducedInTrain` (plus display name and whether endpoints are gated). Which plan, package or add-on grants a feature comes from `Billing:BasePlan:Features`, `Billing:AddOns:N:Features` and `Billing:Packages:N:Features`. `Billing:Mode=Enabled` rejects an unknown feature key. A feature nothing lists is granted to nobody (fail closed); the old "free" access level is gone.
* **Packages.** `Billing:Packages[]` with `Id`, `Name`, `MonthlyPrice`, `PriceId`, `Standalone`, `IncludesConnectivity`, `Features[]`, `IncludesAddOns[]`.
* **Shipped catalogue (face value, `PriceId` null).**
  * Base plan $5: `core.dashboard`, `core.money`, `core.plan`, `core.analyze`, `core.organize`, `integrations.base`; connectivity included (`Connectivity:Included=true`).
  * Add-on `tax` $5: `tax.estimator`. Replaces the old plus/pro/max ($10/$25/$50) add-ons.
  * Connectivity $5/mo `Standalone=true`: provider sync without the base plan.
  * Package `business` $10: `business.accounts` plus the `tax` add-on; `Standalone=false` (extends the base plan, checkout also bills the base line).
  * Package `premium` ("Base Premium") $8: the base features, tax and connectivity; `Standalone=true` (replaces the base plan).
* **Standalone paid time.** Paid periods are written from every paid invoice regardless of its lines, so a connectivity-only or package-only subscriber has an active licence and `AllowsProviderSync` works for them. The subscription row now also records `has_base_plan` and `package_ids` (migration `AddSubscriptionPackages`; existing rows default to `has_base_plan=true`). Base-plan features are granted only when the base plan is on the subscription.
* **Business accounts.** New feature key `business.accounts`. No endpoint exists for it yet, so it is catalogued with `GatesEndpoints=false`; the `RequiresFeature` architecture test begins to require a gated group the day an endpoint adopts it (flip the flag in the same change).
* **Tax is fully gated.** Every `/api/tax` route (profile read and save, estimate with the business-expense input, paystub projection) is in the one group gated by `tax.estimator`; a route sweep test asserts it. Other tax surfaces named in #266/#267 (suggestions) are not in this code base yet; they must join the same group when they land.
* **Sales tax: Stripe Tax.** `Billing:Stripe:AutomaticTax` (default `false`). When on, Checkout sets `automatic_tax[enabled]=true`, `billing_address_collection=required` and `customer_update[address]=auto`. Per Stripe's Checkout rules, automatic tax with an existing Customer needs a usable address on the customer; `customer_update[address]=auto` lets Checkout save the collected address back, otherwise the session is rejected. **Operator items (Stripe dashboard):** enable Stripe Tax, set the origin address, register for each collecting jurisdiction, set product tax codes. Not done by this change.
* **Margin report.** Counts base-plan holders, package subscribers and add-ons; solo-connectivity revenue is not metered yet.

## To confirm with the owner

1. Does the $8 premium replace the base plan ($8 total, the shipped reading: `Standalone=true`) or stack on it ($13)?
2. Does the roughly $10 business package include the base plan ($10 total) or extend it (shipped: it extends, so base $5 plus business $10, with tax included)?
3. Solo connectivity: who buys it with no base plan, and may a solo subscriber use anything else (shipped: sync only, no app features)?
4. Does a non-subscriber keep anything? Shipped: nothing is free once billing is Enabled (fail closed), data and export always remain.
5. Exact prices: $5 / $5 / $5 / ~$10 / $8 are face values and only config.
6. Which concrete features are the "base integrations", and what "business account" gates (no endpoint yet).
7. Should tax stay a separate $5 add-on for premium holders (shipped: included in premium and business via `IncludesAddOns`)?

## Owner decisions, 2026-12-28 (#309, supersede the above where they differ)

1. **Licence accrual: Monthly.** One release train per 12 whole paid months (`Billing:Licence:AccrualMode=Monthly`, `MonthsPerTrain=12`) is now the shipped default; runs add together. `ContinuousYear` stays available as a setting.
2. **Everything requires the $5 base plan; add-ons are layered.** `tax.estimator` needs the base plan plus the `tax` add-on. The draft feature catalogue (base vs add-on vs tiers) is in [the billing catalogue](../self-hosting/billing-catalogue.md) for owner review.
3. **Connectivity is included in the $5 base plan.** There is no separate connectivity line item: `Billing:Connectivity:Included=true`, `Standalone=false` (no solo connectivity SKU), and `Billing:Connectivity:PriceId` is no longer needed.
4. **Sales tax: Stripe Tax.** `Billing:Stripe:AutomaticTax` is `true` by default, so every Checkout session sets `automatic_tax[enabled]=true`. Enabling Stripe Tax and adding tax registrations are manual owner steps in the Stripe dashboard.
5. **The 735 duplicate rows** are decided at prod run time through the setup wizard; nothing to implement.
6. **A lapsed licence keeps its add-ons** (current behaviour), now pinned by `A_lapsed_licence_keeps_the_tax_add_on_it_paid_for_but_not_one_it_never_bought`.