# Billing feature catalogue (draft for owner review)

Status: draft, config-only. Nothing here is enforced until the matching `Billing:*` keys and Stripe Prices exist (#309). Plan membership is configuration (`Billing:BasePlan:Features`, `Billing:AddOns:N:Features`, `Billing:Packages:N:Features`); this page proposes the contents.

Rules decided by the owner:

* Every paid feature requires the **$5 base plan**. Add-ons are layered on top of it; none is sold on its own.
* The **$5 bank connectivity charge is included** in the base plan. There is no separate connectivity line item.
* Sales tax is handled by Stripe Tax (`Billing:Stripe:AutomaticTax=true`). Registration is a manual owner step.
* A lapsed licence keeps the add-ons it paid for, for the release trains its paid months cover.

| Plan or add-on | Price / month | Feature keys | Notes |
| --- | --- | --- | --- |
| Base plan | $5 | `core.dashboard`, `core.money`, `core.plan`, `core.analyze`, `core.organize`, `integrations.base` | Includes bank connectivity (provider sync). Shipped. |
| Add-on `tax` | $5 | `tax.estimator` | Needs the base plan. Shipped. |
| Package `business` | $10 | `business.accounts` plus the `tax` add-on | Extends the base plan (base $5 + $10). Shipped. |
| Package `premium` (Base Premium) | $8 | base features, `tax` add-on, connectivity | Replaces the base plan. Shipped; owner to confirm. |
| Tier $10 (proposed) | $10 | to be assigned, for example future reporting and export features | Draft; layered on the base plan. |
| Tier $25 (proposed) | $25 | to be assigned, for example advanced planning and multi-household features | Draft; layered on the base plan. |
| Tier $50 (proposed) | $50 | to be assigned, for example the full feature set and priority support | Draft; layered on the base plan. |

The $10/$25/$50 rows are placeholders for owner review: each becomes an `AddOns` (or `Packages`) entry with a `PriceId` and a `Features[]` list, and needs no code change. Feature keys not yet in `FeatureCatalogue` must be added there first (an unknown key fails startup when `Billing:Mode=Enabled`).