# Changelog

All notable changes are recorded here. The project follows [Semantic Versioning](https://semver.org/) once
the first tag is cut; until then everything is "Unreleased".

## [Unreleased]

### Added
- Billing via Stripe (ADR 0024 phase B2, issue #284), off by default (`Billing:Mode=Disabled` registers nothing, maps no route and never calls Stripe): `IBillingProvider` with a Stripe.net adapter (Checkout and Customer Portal sessions built from configured Price ids, `POST /api/billing/checkout`, `/portal`, and an anonymous, signature-verified, replay-tolerant, idempotent `POST /api/billing/stripe/webhook` that attributes events by Stripe customer id only), new directory-store tables (`billing_customers`, `subscriptions`, `licences`, `billing_events`, migration `AddBilling`) and a durable licence provider that feeds paid periods and add-ons to the fallback-version evaluator. Enabled billing now validates the Stripe settings at startup and requires the tenant directory. See `docs/self-hosting/billing.md`.
- Operator setup wizard (`/setup`, issue #297), household owner only and switchable off with `Setup:Enabled=false`: a code-defined, resumable step registry for Stripe (test mode by default, live keys only after a typed confirmation, read-only account and price checks), SMTP (connect and authenticate, no mail), social sign-in providers (exact redirect URIs and console links), Turnstile, Quiltt / SimpleFIN / MX, generate-and-show-once encryption and directory keys with backup confirmation, and the Signup and Billing modes behind a readiness gate. State lives in new host-wide tables `setup_steps` and `setup_values` (migration `AddSetupWizard`; secrets sealed with SecretBox v2, never returned or logged); `Billing:*` values are applied to the API at startup below environment variables, which always win. See `docs/self-hosting/setup-wizard.md`.
- Public sign-up (ADR 0022, issue #277), all off by default: a real SMTP account email sender (`Email:Smtp:*`, MailKit; validated at startup, bounded background queue with retries, HTML and text templates, no links or secrets in logs; satisfies the non-Development startup guard), per-address and per-client+address email throttling (`Signup:Throttle:*`, uniform answers), a CAPTCHA hook with Cloudflare Turnstile (`Signup:Captcha:*`) on register and forgot-password, and `/auth/change-password` for signed-in local users. See `docs/self-hosting/public-signup.md`.
- Public sign-up (ADR 0022, off by default via `Signup:Mode`): new `FlowLedger.Identity` project with ASP.NET Core Identity in its own database/schema (local email + password accounts, email confirmation, lockout, Have I Been Pwned check), config-gated Google/Facebook/Microsoft/Apple/X sign-in, a FlowLedger login page, and `Auth:Oidc:ShowOnHosts` to limit the Authentik button to chosen hosts. See `docs/self-hosting/public-signup.md`.
- Tax profile depth: expected annual income, 401(k) deferrals, business profit and federal withholding (so estimates stop guessing gross pay from take-home deposits), yearly child-care cost, and last year's AGI. The estimator now models the qualified business income deduction (below the income threshold) and the child and dependent care credit, and uses last year's AGI for the 110% safe-harbor test. Withholding is counted pro rata as paid. New `tax_profiles` columns via migration `AddTaxProfileDepth`.
- `scripts/tax-private.ps1`: seeds the profile from, and checks the estimator against a filed return in, the git-ignored `private/` folder (nothing personal is committed).
- Tax profile (Settings, `/settings/tax`, `GET/PUT /api/tax/profile`): filing status, state rate, children, 65+ count and prior-year tax are saved once per tenant (new `tax_profiles` table, no identifiers) and used by every estimate.
- The tax estimate now works out itemized deductions from your categories (charity, medical above 7.5% of AGI, property and state/local tax within the SALT cap, mortgage interest from a "Mortgage Interest" category), including categories you create, and adds the age-65+ standard deduction.
- The category picker can create your own category on the spot: a shared picker on the Transactions row and bulk menus, split rows and Change category; budgets accept a new category name.
- Tax estimate (`/tax`, `POST /api/tax/estimate`): US federal income, self-employment, payroll, additional Medicare and net investment income tax for 2025 and 2026 from published IRS figures, with what is still due and quarterly estimated payments (90% / prior-year safe harbor). Reads income and `Taxes/Federal Tax` payments from the ledger; nothing entered is stored. See ADR 0021.

## [0.1.0-rc.2] - 2026-11-28

### Added
- `migrate` compose service (`FlowLedger.Api.dll --migrate`): schema changes are applied once before api/worker start; the API no longer auto-migrates in Production unless `DATABASE__MIGRATEONSTARTUP=true`.
- Object-storage writable and last-sync-age readiness probes; typed, start-up validated Backup/Sync/HomeAssistant options; `API__TENANTID` compose variable.
- `flowledger.sync.*`, `flowledger.outbox.messages` and `flowledger.webhook.received` metrics, Npgsql instrumentation, `Logging__Format=json`, and an append-only `audit_events` log for sensitive actions.
- Tag-triggered release signing (cosign keyless), SBOM and provenance attestations; `/api/status` returns the build version and commit.
- Linux `eng/scripts/backup.sh` / `restore.sh`; CI runs backup -> restore -> row-count compare against the compose stack.
- Persisted ASP.NET Data Protection key ring (`DataProtection__KeyPath`, `web_keys` volume).
- Advisory lock around start-up migrations; explicit cron misfire policy for scheduled jobs.
- Nightly verification workflow (suite x3, TRX upload, issue on failure).
- Threat model, data inventory/retention, runbooks, SLO/capacity, observability and upgrade documentation.
- Issue/PR templates, CODEOWNERS, third-party notices, licence and repository metadata.

- Durable `job_runs` history (shown in `/api/data/status`) and bounded retry with jitter for failed backup/valuation/Home Assistant jobs.
- Budget rollover (per-budget flag, carried amount stored per month), a Subscriptions page with price-change flags, and `alert.raised` webhook delivery (#70); Undo and an exact count for "apply to same merchant" on the transactions grid (#72); MX category coverage in the provider-category hints (#67); the last restore drill, with live vs restored row counts and the raw-archive check, on the Data page (#62); `/api/sync/estimate` counts only accounts the active connector feeds (#65).
- Owner self-service erasure (#189): `POST /api/account/delete-my-data` (body `{"confirmation":"DELETE MY DATA"}`) erases the caller's own tenant through the existing tenant erasure, audited as `tenant.self_delete`; the household tenant is refused. Bank connectors that expose a revoke API are asked first (best effort: MX deletes the tenant's MX user; Quiltt and SimpleFIN are reported as not supported). New `Backup__Retention__*` settings enforce a backup expiry policy: local `backup-*`/`premigrate-*` pruning and `restic forget --prune` with keep-daily/weekly/monthly (defaults 7/4/6) in the scheduled backup job. **Behaviour note:** local snapshot pruning now also runs when no off-site repository is configured, and `premigrate-*` snapshots older than 90 days (never the newest) are removed (`Backup__Retention__PremigrateMaxAgeDays=0` keeps them).

### Changed
- NuGet lock files (#190): every project (except the dev-only AppHost) commits `packages.lock.json`; CI workflows and all three Dockerfiles restore with `--locked-mode`, and the Dockerfile `# syntax` line is pinned by digest. After changing a package version run `dotnet restore FlowLedger.slnx --force-evaluate` (see CONTRIBUTING.md).
- **BEHAVIOUR CHANGE (#139):** `GET /api/data/export` now defaults to the CALLER'S tenant instead of dumping every tenant. The whole-database dump is the explicit `?scope=all` (disaster recovery only; still household tenant + `X-Admin-Token`; documented in `docs/self-hosting/backups-and-recovery.md` and `upgrading.md`). Scripts that fetched the export for disaster recovery must add `?scope=all`. The Data page now offers "Export my data" and "Full database dump (disaster recovery)".
- Multi-user secure defaults when OIDC is on (#135, #145, #159), each with a legacy opt-out documented in `docs/self-hosting/upgrading.md`: signed tenant assertion required (`API__TENANTSIGNINGKEY`), household tenant id must not be the well-known constant, sign-up defaults to InviteOnly (`AUTH__SIGNUP__MODE`, `AUTH__SIGNUP__LEGACYOPEN`), absolute session cap `AUTH__SESSION__ABSOLUTEMAXDAYS` (30), and a `__Host-` session cookie (signs everyone out once).
- GitHub Actions are pinned by commit SHA; Dependabot auto-merge skips major updates.
- Compose smoke test also runs on pull requests; tagged builds gate on fixable CRITICAL vulnerabilities.

### Removed
- A tracked one-off data-fix SQL script that contained personal identifiers (history scrub decision pending).
