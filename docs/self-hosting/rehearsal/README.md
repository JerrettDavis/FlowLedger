# Open sign-up rollout rehearsal (issue #307)

[`open-signup-rehearsal-2026-12-03.txt`](open-signup-rehearsal-2026-12-03.txt) is the sanitized output of
[`scripts/rehearsal/open-signup-rehearsal.sh`](../../../scripts/rehearsal/open-signup-rehearsal.sh), which walks
[the rollout runbook](../open-signup-rollout.md) end to end on a **throwaway local stack**: one disposable `postgres:17-alpine` container bound to
`127.0.0.1:55440`, the published Api image-equivalent (`dotnet publish -c Release`) run as `Environment=Staging`, demo data from the Simulated provider. Each stage
runs forward, is verified, rolls back, is verified again, and (where the runbook continues from it) goes forward again.

Result of the run recorded here: **163 checks passed, 0 failed**.

| Stage | Forward | Rollback | What was exercised |
| --- | --- | --- | --- |
| 0 backup, pre-flight, offboard | ok | ok | `backup-now` with restore drill, the read-only duplicate-tenant query, `pg_dump`, household offboarding refused (409), wrong `confirmTenantId` refused (400), mirror tenant offboarded, snapshot restore recovers it |
| 1 directory | ok | ok | directory equal to the ledger refused, `--migrate`, `--directory-populate --dry-run`, real, idempotent re-run, directory backup + drill, `Directory=false` |
| 2 column encryption | ok | ok | verify before (3), dry run mints no key, pilot tenant, all tenants, strict reads, three negative guards (refuse to start x2, Warn gives `Degraded`), strict off, `Write=false`, `decrypt-all` (dry run, pilot, all), `verify --require-decrypted`, flag off, forward again |
| 3 blind fingerprint + text | ok | ok | read stage, write stage, text backfill refused while a clear fingerprint remains, fingerprint backfill, `--require-complete`; text group backfill and in-memory list/search; text-only rollback; fingerprint stage 2 to 1; both flags off refused; restore of the pre-stage-3 dumps read with the escrowed KEK and directory key; a wrong KEK cannot read; forward again, strict reads |
| 4 row-level security | ok | ok | roles, `--migrate` applies 28 policies, runtime role NOBYPASSRLS (zero rows without a tenant, no cross-tenant rows, no DDL), backup under the runtime role (fails until it has `CREATEDB` + `SET session_replication_role`), CLI commands as the runtime role, rollback SQL, flag off, forward again |
| 5 sharding + `--shard-move` | ok | ok | exit 2 with sharding off, two-shard `--migrate`, `/ready`, dry run, move to shard `b` (rows, ciphertext still readable), move back, sharding off |
| ops key rotation + crypto-shred | ok | ok | `--key-rotate-kek` (dry run, real, idempotent, only the new KEK reads), rotate back, `--key-rotate-dek` + `--resume`, crypto-shred token round trip, household refused |
| 6 setup wizard (API side) | ok | n/a | household 200, other tenant 403, `PUT /api/setup/mode` Open/Enabled refused (409) until verified |
| 7 issuer pin | ok | ok | takeover demonstrated without the pin; denied with it; owner unaffected |
| 8 sign-up Invite then Open (API side) | ok | ok | uninvited 403, unverified invite 403, invited 200; Open 200; back to Invite, back to Closed (needs `Api:TenantSigningKey`) |
| 9 billing (API side, placeholders) | ok | ok | `Billing:Mode=Enabled` (merged #321 keys: packages, tax add-on, standalone connectivity) with obvious Stripe placeholders starts and maps `/api/billing/status`; Disabled gives 404; Enabled without the directory refused |

## Run it yourself

Needs docker, the .NET SDK (the script publishes the Api once), `curl` and `openssl`; runs in Git Bash, Linux or macOS. It refuses any connection string that is
not the rehearsal host and port, unsets inherited FlowLedger / Stripe / connection-string variables first, generates its own throwaway keys per run and
redacts them from the output.

```bash
bash scripts/rehearsal/open-signup-rehearsal.sh > rehearsal.log 2>&1   # about 20 minutes; add --keep to keep the container, --stop-after N to stop early
```

## What this does NOT prove (operator-only, or out of scope for a local stack)

* The **web host**, real **SMTP**, **Turnstile**, the **OAuth apps**, **Stripe** (live or test calls: only shape-valid placeholders were used and nothing is sent) and **Stripe Tax**.
* The **worker** process and a rolling deploy of several instances (the "every instance first" ordering is rehearsed as ordered restarts of one Api).
* Production data volume (in-memory text search latency, backfill duration) and the signed-tenant header (`X-Tenant-Sig`) path of a multi-user deployment.
* Rehearsal-only shortcuts: `TenantEncryption:DekCacheTtl=00:00:05` and `TenantProtection:ShardCacheSeconds=2`.

## Defects and gaps found

* **#319** the RLS rollback exists only as a test-only method; the runbook ships an equivalent SQL block that was exercised here.
* **#320** the nightly restore drill runs as the runtime role, which needs `CREATEDB` and `SET session_replication_role` once RLS is on.
* **#322** `/ready` reports `Degraded` without naming the check (HTTP 200).
* Documentation gaps fixed in the runbook: `DataAdmin:Key` / `X-Admin-Token` is required for `/api/data/*` outside Development, and `Api:TenantSigningKey` is required as soon as `Signup:Mode` is on.
