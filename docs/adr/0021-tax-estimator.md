# ADR 0021: Tax liability estimator

Status: Accepted and implemented

## Context

Users want to know roughly what they will owe in tax this year and what to pay each quarter. FlowLedger already has the
inputs that matter (income deposits and `Taxes/Federal Tax` / `Taxes/State Tax` payments) but no way to turn them into a
liability.

## Decision

- **Pure engine, bundled public constants.** `TaxEngine` (Application, no I/O) applies the IRS brackets, standard deductions,
  capital-gains thresholds, Social Security wage base and child credit for **2025 and 2026**, held in `TaxYearParameters`.
  The figures are public inflation-adjustment numbers (Rev. Proc. 2025-32, IR-2025-103, IRS rate pages); they are not
  personal data. A new year is a new `TaxYearParameters` entry plus tests, nothing else.
- **No new dependency.** There is no maintained .NET federal-tax library worth taking on (the established engines, such as
  Tax-Calculator and OpenFisca, are Python/heavy and would be a sidecar). The bracket maths is small, deterministic and
  covered by hand-computed tests, so we own it.
- **Nothing stored.** `POST /api/tax/estimate` takes the inputs per request. Filing status, deductions and so on live only in
  the page. There is no migration and no tax profile table, so there is no new personal data at rest.
- **Ledger as default input.** Blank income uses ledger deposits (straight-line annualised once at least 30 days of the year
  have passed) and is explicitly labelled as an assumption: deposits that are take-home pay understate gross wages.
  `Taxes/Federal Tax` debits are counted as payments already made.
- **Scope.** Federal income tax (ordinary + 0/15/20% gains stacked), self-employment tax, additional Medicare, NIIT, child
  tax credit, employee FICA (shown, assumed withheld), a flat user-supplied state rate, and the 90% / prior-year safe-harbor
  quarterly schedule. **Not modelled:** QBI deduction, AMT, other credits, above-the-line adjustments other than half of SE
  tax, state specifics. The disclaimer says so.

## Consequences

- The 2026 figures should be re-checked against the final IRS publications each year; 2027 needs a new entry (the API
  returns 400 for unsupported years rather than guessing).
- Because the engine overstates for QBI-eligible self-employed users, the estimate errs on the side of paying too much, not too little.

## Addendum: saved profile and category-derived deductions

- **Profile persisted.** Filing status, state rate, children, how many of the taxpayer/spouse are 65+, and prior-year tax are saved per tenant
  in `tax_profiles` (one row, no name, birth date or identifiers) and edited at Settings > Tax profile. Estimate requests that omit them use
  the profile; a value in the request still overrides it.
- **Deductions from categories.** `DeductionEstimator` classifies the year's spending by category name, so user-created categories count the same
  as defaults: charity, medical, property and state/local income tax, and mortgage interest (only from a category that says "Mortgage Interest",
  since the default "Housing/Mortgage" mixes in principal). The engine itemizes when that total, after the SALT cap and its high-income
  phase-down, the 7.5% medical floor and the 60% charity limit, beats the standard deduction. Typing an itemized total still overrides it.
- **Unconfirmed figures:** the 2026 additional standard deduction ($2,050 / $1,650) is from Tax Foundation citing Rev. Proc. 2025-32, and the 2026
  SALT cap ($40,400) is the statutory 2025 figure raised 1%; neither was read from IRS text. The $6,000 senior deduction and student-loan interest
  are not modelled.

## Addendum: profile depth, QBI and the care credit

- **Expected annual income in the profile.** Ledger deposits are normally take-home pay, so gross wages, 401(k) deferrals, business profit,
  other income and annual federal withholding can be saved in the profile. Precedence is the value typed for an estimate, then the profile,
  then ledger deposits. Withholding counts as paid pro rata to the share of the year elapsed.
- **QBI deduction** is 20% of net self-employment profit (after half of SE tax), capped at 20% of taxable income excluding gains, and only
  below the threshold (which equals the start of the 32% bracket for every status). Above it the wage and property limits apply and the
  deduction is left out with a note. **Child and dependent care credit** uses the 2025 rate schedule (35% falling to 20%) and the $3,000 /
  $6,000 cost caps; the 2026 law raises the rate at lower incomes and is not modelled.
- **Calibration.** `scripts/tax-private.ps1 -Action Validate` replays a filed return from the git-ignored `private/` folder through the API;
  with QBI and the care credit the estimator reproduced a real 2025 joint return to within a dollar.

## Addendum: pay stub projection

- `POST /api/tax/paystub-projection` takes one pay stub's year-to-date and per-paycheck figures (pay date, frequency, gross, federal taxable earnings, 401(k), health and other pre-tax, federal and state withholding) and projects them to December 31 at the current run rate. It returns suggested `expectedWages`, `expectedPreTaxRetirement` and `expectedFederalWithholding` for the profile. Stateless: stub figures are never stored, only the three profile fields the user chooses to save.
- Section 125 premiums are folded into pre-tax deductions; suggested wages are box 1 plus deductions so imputed income (such as excess group life) is kept. Bonuses and their withholding are not projected unless entered.
- Settings > Tax profile has a "Fill expected income from a pay stub" panel; `scripts/tax-private.ps1 -Action Paystub [-Apply]` does the same from the git-ignored `private/paystub.json`.

## Addendum: suggestions

- `TaxSuggestions` (pure, Application) turns an estimate into ordered planning ideas returned as `suggestions` on `POST /api/tax/estimate`: make the next estimated payment (or set money aside when the safe harbor is already met), raise or lower paycheck withholding, extra pre-tax retirement, a SEP-IRA / solo 401(k) and timing business purchases for self-employed profit, a dependent care FSA, and gift bunching when close to itemizing.
- Savings are not a rule of thumb: each idea re-runs `TaxEngine` with the change and reports the drop in federal plus rough state tax. Ideas under $50 are dropped; the payment idea sorts first, then by savings.
- Only the current tax year gets suggestions (a finished year cannot be acted on, a future year has no income to react to).
- Limits used (401(k) $23,500 / $24,500, dependent care FSA $5,000 / $7,500) are public IRS figures; the 2026 ones are from the November 2025 notices and were not re-read from IRS text. The pre-tax retirement amount in the profile can include health premiums, so 401(k) room is understated rather than overstated.

## Addendum: business categories

- Mint is the baseline, not the limit. `DefaultCategories.Extended` adds FlowLedger-native `Business/...` defaults (Financial Advice, Professional Fees, Software & Subscriptions, Equipment, Travel, Meals, Contract Labor, Insurance, Marketing, Home Office). Seeding is additive, so existing tenants get them from Categories > restore defaults; users can still create any category of their own.
- The estimate treats any category whose path starts with `Business/` or `Business Services/` (including user-created ones) as business spend and returns the year-to-date total as `deductions.businessExpenses`. It is shown as a hint and is not subtracted automatically, because the profit in a tax profile may already be net of those costs; the person confirms by entering it as additional business expenses.

## Addendum: business expenses

- `POST /api/tax/estimate` accepts `businessExpenses`: costs of the business that are not yet netted out of the self-employment profit (a planned or unrecorded expense). It is subtracted from the profit before SE tax and the QBI deduction, and the estimate adds an assumption that only costs of the business itself qualify. Personal investment advice and money management fees are not deductible (the miscellaneous itemized deduction was suspended and then made permanent); only the part that is a cost of the business, such as setting up a SEP-IRA or solo 401(k) for it, can be.
