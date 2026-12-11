# Operator runbook index

Every operator workflow in one table: where to do it in the app, the command to run when there is one, and the document that explains it. If you do not know
what to do next, open **`/setup/hub`** (the onboarding hub, household owner only): it lists every setup step and pre-flight rehearsal in dependency order,
shows what is verified, in progress, failed or blocked, and has one button for the next thing to do. The same data is at `GET /api/setup/hub`.

Nothing here is automatic: each action is run by you. Commands run on the API host as `dotnet FlowLedger.Api.dll <flag>` (the API image: the same flags on its
entrypoint) and print what they did; none prints a key.

## Which workflow, where

| Workflow | In the app | Command | Read |
|---|---|---|---|
| Keys: generate, escrow, prove the escrow copy | Setup: **Encryption and directory keys** (generate once, confirm the escrow read-back), then **Pre-flight rehearsals**, stage 1 (prove the pasted copy) | `--kek-escrow generate --escrow-file F`, then `--kek-escrow verify --escrow-file <copy fetched from escrow>` | [key-management.md](key-management.md), [open-signup-rollout.md](open-signup-rollout.md) (Stage 0.1), [../runbooks/key-rotation.md](../runbooks/key-rotation.md) |
| Key rotation and crypto-shred | none (not a wizard action) | `--key-rotate-kek`, `--key-rotate-dek`, `--tenant-crypto-shred` | [../runbooks/key-rotation.md](../runbooks/key-rotation.md), [open-signup-rollout.md](open-signup-rollout.md) (Key rotation) |
| Email (SMTP) | Setup: **Email (SMTP)** (verify, send a test email, check SPF/DKIM/DMARC), then **Pre-flight rehearsals**, stage 4 | none | [setup-wizard.md](setup-wizard.md), [public-signup.md](public-signup.md) |
| Stripe billing | Setup: **Stripe billing** (preview, then create in Stripe, in test mode), then **Pre-flight rehearsals**, stage 3 | none | [setup-wizard.md](setup-wizard.md), [billing.md](billing.md) |
| Turnstile (bot protection) | Setup: **Bot protection (Cloudflare Turnstile)**; required before sign-up can be Open | none | [setup-wizard.md](setup-wizard.md), [public-signup.md](public-signup.md) |
| OAuth providers (Google, Facebook, Microsoft, Apple, X) | Setup: one step per provider; it shows the redirect URI to register and a link to the provider console | none | [setup-wizard.md](setup-wizard.md), [multi-user-auth.md](multi-user-auth.md) |
| SimpleFIN and MX bank data | Setup: **SimpleFIN Bridge** and **MX bank data** (one read-only call each); Quiltt is a presence check | none | [setup-wizard.md](setup-wizard.md), [../architecture/mx-integration.md](../architecture/mx-integration.md) |
| Data rollout (migrate, directory, backfills) | Setup: **Data rollout** shows the last recorded result (read-only) | `--rollout` (plan), then `--rollout --apply --snapshot`; the stages: `--migrate`, `--directory-populate`, `--column-encryption-backfill`, `--fingerprint-backfill` | [open-signup-rollout.md](open-signup-rollout.md) (One-command rollout), [upgrading.md](upgrading.md) |
| Duplicate tenant (ADR 0014) | Setup: **Pre-flight rehearsals**, stage 2 (check, verified snapshot, remove with the typed token) | `--duplicate-tenant-cleanup`, `--duplicate-tenant-cleanup --snapshot`, `--duplicate-tenant-cleanup --remove <tenantId> --confirm <token>` | [setup-wizard.md](setup-wizard.md), [../runbooks/tenant-deletion.md](../runbooks/tenant-deletion.md) |
| Tenant roles | Setup: **Tenant roles** (read-only: is the flag enforced); then **Linked logins** to confirm your own login shows as owner | none (deploy setting `Tenancy__Roles__Enabled=true` on the API and the Web app) | [multi-user-auth.md](multi-user-auth.md), [setup-wizard.md](setup-wizard.md) |
| Backups and restore drill | none for routine runs; the rehearsal snapshot and the removal gate use the same code | `POST /api/data/backup-now` (admin token), or `--duplicate-tenant-cleanup --snapshot`, or `--rollout --apply --snapshot` | [backups-and-recovery.md](backups-and-recovery.md), [../runbooks/restore.md](../runbooks/restore.md) |
| Go live: sign-up and billing modes | Setup: **Go live** (refused until the steps it needs are verified) | none (the modes themselves are `Signup__Mode` and `Billing__Mode` in your environment) | [setup-wizard.md](setup-wizard.md) (Readiness gate), [open-signup-rollout.md](open-signup-rollout.md) |

## Checking an installation without opening the app

`GET /ready` keeps its plain-text status body (`Healthy`, `Degraded` or `Unhealthy`) for probes. A caller that sends `Accept: application/json` also gets, in the
`setup-wizard` check, the number of **required** setup steps not yet verified and of optional ones open. No step name, gate label, value, key, URL or
error message is in it (names are on the household-only hub, `/setup/hub`). The HTTP status never changes because of an open step. It reports `Degraded` (still HTTP 200) only when a mode is switched on in the
environment (`Signup__Mode=Invite` or `Open`, `Billing__Mode=Enabled`) while a step that mode needs is not verified **and** the wizard has been used on this
installation; the check is a prompt to finish the wizard, not a reason to pull the API out of rotation. Details: [observability.md](observability.md).

## Order, if you want one sentence

Public address, keys (and escrow them), email, Turnstile, the providers you use, Stripe in test mode, the four rehearsals, then Go live with `Invite` before `Open`.
The hub shows this order with your current position in it.
