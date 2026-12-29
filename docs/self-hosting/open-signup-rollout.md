# Open sign-up rollout runbook (staged, reversible)

This is the order in which to turn on everything that open public sign-up depends on: tenant directory, per-tenant encryption, blind fingerprints,
row-level security, optional sharding, the operator setup wizard, sign-up and billing. Every stage lists its preconditions, the exact configuration, the
exact commands, how to verify it, what to watch, and how to **roll it back**. It was rehearsed end to end, forward and every rollback, on a throwaway
local stack: see [the rehearsal log](rehearsal/README.md) (issue #307).

Everything here is **operator-only** and **nothing in the repository runs it for you**. Read the design first:
[ADR 0022](../adr/0022-public-signup-identity.md), [ADR 0023](../adr/0023-tenant-data-protection.md) and its addenda
([P1](../adr/0023-p1-envelope-encryption-addendum.md), [P2](../adr/0023-p2-directory-store-addendum.md), [P3](../adr/0023-p3-row-level-security-addendum.md),
[P4](../adr/0023-p4-column-encryption-addendum.md), [P5 router](../adr/0023-p5-shard-router-addendum.md), [P5 move](../adr/0023-p5-shard-move-addendum.md),
[P6](../adr/0023-p6-key-rotation-crypto-shred-addendum.md)), [ADR 0024](../adr/0024-billing-and-licensing.md), and
[public sign-up](public-signup.md), [setup wizard](setup-wizard.md), [billing](billing.md), [backups](backups-and-recovery.md).

## Conventions

* **Config keys** are written `A:B` (appsettings) and `A__B` (environment variable, what compose uses). Set every protection flag on **every host that
  opens the ledger: api, worker and the one-shot commands**. The web host never opens the ledger (it has no ledger connection string).
* **One-shot commands** are `dotnet FlowLedger.Api.dll <flag>` and run no web server. With compose, run them from the api image with the **same environment
  as the api** (database, directory, keys, flags): `docker compose --profile full run --rm --no-deps api <flag>`. The image entrypoint is
  `dotnet FlowLedger.Api.dll`. (Wiring the protection settings into the compose files is tracked separately, #311.) Exit codes are listed per command and
  matter: `3` usually means "work remains, run again", not "broken".
* `<household>` is the household tenant id (`Api:TenantId`, or the id stored on first start). `<tenant>` is a ledger tenant id (a GUID).
* Every stage ends in a state you can stay in. **Do not start a stage before the previous one verified clean.** Between stages, wait at least one
  nightly backup cycle (or run one by hand, below) so there is always a verified snapshot from before the change.

## The one-way doors (read before starting)

| Door | Why it is one way | What stays possible |
| --- | --- | --- |
| `TenantProtection:DirectoryKey` | It derives every pseudonymous ledger tenant id. Rotating it re-keys every tenant (a migration, not a config change). **Never change it after Stage 1.** | Escrow it before you populate. |
| `TenantEncryption:Kek` | Loss of every copy loses every encrypted row, in every backup, for every tenant. | `--key-rotate-kek` (rotation is online and reversible while the previous KEK is kept). |
| Directory off after Stage 2 | DEKs live in the directory database. Turning the directory off with ciphertext in the ledger strands that data. | Directory off is only a rollback of **Stage 1** (before any DEK exists). After Stage 2 the way back is decrypt-all first. |
| Blind fingerprints (Stage 3) | A blind fingerprint is a one-way keyed hash. With both fingerprint flags off and `b1:`/`b1p:` rows present the host **refuses to start**. | Stage 2 back to stage 1 (`BlindFingerprint=false`, `BlindFingerprintRead=true`) at any time. A clear fingerprint can only come back from a backup. `TenantEncryption` and the directory therefore stay on after Stage 3 unless you restore a pre-Stage-3 backup. |
| Tenant offboarding (Stage 0) and crypto-shred | Erases every row. | Only a snapshot taken before. |
| Sharding off (Stage 5) | Only valid when **every** tenant is back on `primary` (otherwise those tenants fail closed). | `--shard-move <tenant> primary` per tenant, then the flag. |

Rollbacks run in strict reverse dependency order: text encryption, then blind fingerprint (back to the read stage only), then core column encryption, then RLS,
then sharding is independent. The per-stage sections give the exact sequence.

## Operator-only actions (nothing below runs without you)

The rehearsals in this list, and the steps behind them, are driven from the setup wizard's **Pre-flight rehearsals** step ([setup-wizard.md](setup-wizard.md)): you
start each one there and the application records the result, but it still never runs anything by itself, and the keys, the real provider accounts and the flag flips stay yours.

- [ ] **Key escrow** (see [key-management.md](key-management.md) for escrow, rotation, the DEK cache window and recovery). Two independent, offline-recoverable copies of the KEK and of `TenantProtection:DirectoryKey` (and `Secrets:EncryptionKey`, `Api:TenantSigningKey`, `DataAdmin:Key`), kept somewhere that survives the loss of the host **and** of the backup repository. Rehearse a restore with them (Stage 0): the wizard's **Pre-flight rehearsals** step proves a pasted escrow copy of the KEK (and the directory key) without storing it, so you do not need the CLI.
- [ ] **Production migrations and backfills.** Every `--migrate`, `--directory-populate`, `--column-encryption-*`, `--fingerprint-*`, `--shard-move`, `--key-rotate-*`, `--tenant-crypto-shred` below, and every flag flip, is run by you against production. No automation runs them.
- [ ] **Postgres roles.** Create the runtime role (`NOBYPASSRLS`, DML only), the migrator role, the directory role, and (sharding) a database and role per shard.
- [ ] **The duplicate-tenant decision (ADR 0014).** You decide which tenant is the real household. Nobody else can. The wizard detects the mirror, takes the verified snapshot and removes the duplicate behind a typed confirmation (primary shard only); it never chooses for you.
- [ ] **OAuth apps.** Register a Google, Facebook, Microsoft, Apple and/or X application yourself in each provider's console, with the redirect URIs the setup wizard shows. The wizard checks that credentials are present; only the provider proves the redirect URI.
- [ ] **SMTP.** A real mail account (host, port, credentials, a verified sender domain: SPF, DKIM). The Setup page's Email step can send a test message and check SPF, DKIM and DMARC for you, with the records to paste ([setup-wizard.md](setup-wizard.md)). Sign-up is refused outside Development without a real sender.
- [ ] **Cloudflare Turnstile.** Create the site, copy the site key and secret key (needed for `Open`).
- [ ] **Stripe.** Create the products and recurring prices in **test mode** first; the portal configuration; the webhook endpoint (`{Signup:PublicBaseUrl}/api/billing/stripe/webhook`, the six events listed in [billing.md](billing.md)); **Stripe Tax registration** and tax settings for your jurisdictions; then repeat in live mode and type the live-key confirmation in the wizard.
- [ ] **Public address, TLS, DNS, reverse proxy, forwarded headers** ([production.md](production.md)).
- [ ] **Off-site backup** (restic repository and its password) and a **restore drill** you have watched succeed.
- [ ] **Flag flips**: `Signup:Mode`, `Billing:Mode`, each `TenantProtection:*`. Each is a deploy of your environment, not a button in the application (the wizard's mode switch only gates, see Stage 6).

---

## Stage 0: pre-flight (keys, backup, the duplicate tenant)

Nothing in FlowLedger changes in this stage except the optional offboarding.

### 0.1 Generate and escrow keys

```bash
openssl rand -base64 32   # TenantEncryption:Kek            (32 random bytes, base64)
openssl rand -base64 32   # TenantProtection:DirectoryKey   (32 random bytes, base64; or a file with DirectoryKeyFile)
openssl rand -hex 32      # DataAdmin:Key                   (>= 32 chars; callers send it as X-Admin-Token)
```

`TenantEncryption:KekFile` and `TenantProtection:DirectoryKeyFile` read a file instead (first valid line); prefer mounted secrets over environment values.
**Do not continue until the escrow copies exist and you have read one back** (the wizard's *Pre-flight rehearsals* step does the read-back: paste the copy, it must unwrap every data key on its own). The wizard's *Encryption and directory keys* step can generate them once and
asks you to confirm the backup, but a key stored only in the database it protects is no escrow.

### 0.2 Backups and a restore drill

Take a verified snapshot and confirm the scheduled drill passes **before** any change:

```bash
# Whole-database snapshot + restore drill + off-site copy, the same code path as the nightly job (household tenant, admin token):
curl -sS -X POST "$API/api/data/backup-now" -H "X-Api-Key: $API_KEY" -H "X-Admin-Token: $DATA_ADMIN_KEY" -H "X-Tenant-Id: <household>" # plus X-Tenant-Sig when signed tenants are required
# Independent logical dump (works with no application at all):
pg_dump -Fc -h <host> -U <owner role> flowledger > flowledger-pre-rollout.dump
```

* **Preferred (#320): give the drill its own role.** Set `ConnectionStrings:flowledger-drill` (env `ConnectionStrings__flowledger-drill`) on the **worker** (and on the api if you use `backup-now`) to a
  dedicated login with `CREATEDB` and the right to `SET session_replication_role`, and the scheduled backup and `backup-now` create, load and drop the scratch
  database with it, so the runtime role stays plain (NOBYPASSRLS, NOCREATEDB). The snapshot itself and the live row counts still use `ConnectionStrings:flowledger`.
  The tenant directory drill does **not** reuse it: give the directory its own `ConnectionStrings:flowledger-drill-directory`, else it uses the directory connection; a non-primary shard may have its own `ConnectionStrings:flowledger-drill-shard-<name>`, else it falls back to its shard connection. A drill connection must point at the same server (host and port) as the database it drills, or the drill refuses to start. The AppHost forwards the drill strings to the worker only (the scheduled backup); `POST /api/data/backup-now` runs in the api and therefore needs the same variables set on the api to use them, otherwise it falls back to the runtime role. Create it once, e.g. `CREATE ROLE flowledger_drill LOGIN PASSWORD '...' NOSUPERUSER NOBYPASSRLS CREATEDB;` then on PostgreSQL 15+
  `GRANT SET ON PARAMETER session_replication_role TO flowledger_drill;` (older versions need a superuser drill role). Unset keeps today's behaviour (next bullet).
* Without a drill role, the drill creates a scratch database, so the role in `ConnectionStrings:flowledger` needs **`CREATEDB`** and the right to
  **`SET session_replication_role`** (superuser, or on PostgreSQL 15+ `GRANT SET ON PARAMETER session_replication_role TO <role>`). Without it
  `backup-now` returns 500 with `permission denied to set parameter "session_replication_role"` (or `permission denied to create database` without `CREATEDB`).
  Do this **before** Stage 4 as well: see Stage 4, where the runtime role becomes the drill role.
* Practice the restore at least once: restore the dump into an empty scratch database, point a throwaway host at it, and read data
  ([backups-and-recovery.md](backups-and-recovery.md)). A backup you have not restored is not a backup.
* **After every stage that writes ciphertext or hashes (2 and 3) take a fresh pair of dumps (ledger **and** directory) first.** They are the only way back from the one-way doors.

### 0.3 The ADR 0014 duplicate tenant (735 rows): identify, snapshot, then offboard

ADR 0014 records a second household tenant that mirrors 735 rows of the first. Left alone it would be encrypted, fingerprinted, billed and given a directory
row like any other tenant. The application cannot know which one is the real household: **you decide.**

**In the wizard.** The setup page's *Pre-flight rehearsals* step runs this stage for you: *Check*, *Take a verified snapshot*, then *Remove tenant* behind the typed confirmation, with the same refusals as the command below (it also needs the key escrow rehearsal passed). Primary shard only.

**Guided command (issue #338).** The steps below can also be driven by one idempotent command, which never picks the tenant for you:

```bash
dotnet FlowLedger.Api.dll --duplicate-tenant-cleanup                       # read-only: tenants, logins, data, and which tenants mirror each other by transaction content
dotnet FlowLedger.Api.dll --duplicate-tenant-cleanup --snapshot            # verified snapshot + restore drill (the same code as backup-now)
dotnet FlowLedger.Api.dll --duplicate-tenant-cleanup --remove <tenant>     # prints the token; changes nothing
dotnet FlowLedger.Api.dll --duplicate-tenant-cleanup --remove <tenant> --confirm remove-<token>
```

Removal runs only for a tenant that detection still flags as one side of a mirrored pair (at least 90% of the smaller tenant's plaintext transaction content has a twin), never the household tenant, only with the echoed token, and only when a snapshot with a passing restore drill finished in the last 60 minutes (`--max-backup-age-minutes N`). It uses the same erasure as the offboard route and re-counts the tenant's transactions afterwards. Exit codes: 0 ok, 1 failure, 2 not configured, 3 nothing or ambiguous (decide by hand), 4 refused or preview (nothing changed). The manual steps follow for operators who prefer them.

1. Run the read-only query below against the ledger (as the owner role). It lists every tenant with its logins (issuer, email), when it was created, and
   how much data it holds, then the pairs of tenants that share rows. It changes nothing and reads no encrypted column. The same file is
   [`scripts/rehearsal/preflight-duplicate-tenants.sql`](../../scripts/rehearsal/preflight-duplicate-tenants.sql), which the rehearsal executed unmodified.

   ```sql
   BEGIN READ ONLY;
   SET LOCAL app.unscoped = 'on';

   SELECT t.id                                   AS tenant_id,
          t.status,
          t.created_utc                          AS tenant_created_utc,
          COALESCE(l.logins, 0)                  AS logins,
          l.issuers,
          l.emails,
          l.first_login_utc,
          l.last_login_utc,
          COALESCE(a.accounts, 0)                AS accounts,
          COALESCE(x.transactions, 0)            AS transactions,
          x.first_posted,
          x.last_posted,
          x.last_row_created_at
   FROM tenants t
   LEFT JOIN (SELECT tenant_id,
                     count(*)                          AS logins,
                     string_agg(DISTINCT issuer, ', ') AS issuers,
                     string_agg(DISTINCT email, ', ')  AS emails,
                     min(created_utc)                  AS first_login_utc,
                     max(last_login_utc)               AS last_login_utc
              FROM app_users GROUP BY tenant_id) l ON l.tenant_id = t.id
   LEFT JOIN (SELECT tenant_id, count(*) AS accounts FROM accounts GROUP BY tenant_id) a ON a.tenant_id = t.id
   LEFT JOIN (SELECT tenant_id,
                     count(*)          AS transactions,
                     min(posted_date)  AS first_posted,
                     max(posted_date)  AS last_posted,
                     max(created_at)   AS last_row_created_at
              FROM transactions GROUP BY tenant_id) x ON x.tenant_id = t.id
   ORDER BY t.created_utc, t.id;

   SELECT a.tenant_id AS tenant_a, b.tenant_id AS tenant_b, count(DISTINCT a.id) AS rows_of_a_with_a_twin_in_b
   FROM transactions a
   JOIN transactions b
     ON a.tenant_id < b.tenant_id
    AND a.posted_date = b.posted_date
    AND a.direction = b.direction
    AND a.source = b.source
   GROUP BY a.tenant_id, b.tenant_id
   ORDER BY rows_of_a_with_a_twin_in_b DESC;

   ROLLBACK;
   ```

   Which tenant is "real" is shown by the login that is yours (your issuer and email in `emails`), the tenant id you configured as `Api:TenantId` /
   `Tenancy:LegacyTenantId` (the household), which one holds your bank connections, and which one you actually use. **The household tenant can never be
   offboarded** (the API answers 409): if the mirror is the one holding the data you want, fix `Api:TenantId` / the `Tenancy:LegacyOwner*` mapping
   first; that is a configuration change, not an offboarding.
2. **Snapshot** (0.2) *after* you have decided and *before* offboarding. Keep that dump until you are certain.
3. Offboard the other tenant. The route is household-only and needs the admin token; the body must echo the id:

   ```bash
   curl -sS -X POST "$API/api/data/tenants/<duplicate>/offboard" \
     -H "X-Api-Key: $API_KEY" -H "X-Admin-Token: $DATA_ADMIN_KEY" -H "X-Tenant-Id: <household>" \
     -H "Content-Type: application/json" -d '{"confirmTenantId":"<duplicate>"}'
   ```

   `409` = it is the household (refused), `400` = the id in the body differs from the route, `404` = unknown tenant. On success it returns the rows deleted
   per table. With signed tenants required (OIDC on) the request also needs `X-Tenant-Sig`; use whatever signed client you use for the other `/api/data`
   routes. Offboarding is irreversible except from the snapshot.
4. Verify: rerun the first query: the tenant has no rows (its registry row stays, status `deleted`, as the audit record, and `--directory-populate` will later
   carry that row into the directory).

**Rollback of Stage 0:** restore the snapshot into a scratch database and, if you must, copy the tenant back; the drill in the rehearsal proves the snapshot
still holds all of the offboarded tenant's rows.

---

## Stage 1: escrow, directory store, `--directory-populate` (ADR 0023 P2)

**Preconditions:** Stage 0 complete; a separate database (or at least a separate database **and** role) for the directory; both keys escrowed.

**Configuration** (api, worker, one-shots; `--migrate` too):

| Key | Value |
| --- | --- |
| `ConnectionStrings:directory` (`ConnectionStrings__directory`) | The directory database, its own role. Startup **fails** if it equals `ConnectionStrings:flowledger` (same text, or same host + port + database + user). |
| `TenantProtection:DirectoryKey` or `:DirectoryKeyFile` | The escrowed 32-byte base64 key. |
| `TenantProtection:Directory` | `true` |

**Commands** (in this order):

```bash
dotnet FlowLedger.Api.dll --migrate                          # creates the `directory` schema (own migration history); exit 0
dotnet FlowLedger.Api.dll --directory-populate --dry-run     # prints what would be added; writes nothing; exit 0 (2 = directory not enabled)
dotnet FlowLedger.Api.dll --directory-populate               # idempotent, resumable, read-only on the ledger
dotnet FlowLedger.Api.dll --directory-populate               # a second run must create 0 tenants and 0 logins
```

Then restart api and worker with the flag on.

**Verify:** the second `--directory-populate` prints `0 created`; the directory holds one tenant per ledger tenant (plus the registry row of an offboarded tenant)
and one login per `app_users` row; the api serves the household unchanged; `POST /api/data/backup-now` now also writes `directory/backup-*` under `Backup:Directory`
and its drill passes (it needs `CREATEDB` on the directory server too).

**Monitoring:** `/ready` stays 200; the backup run metric `flowledger.backup.runs{outcome="failure"}` stays at 0 (a failed directory snapshot fails the run).

**Rollback:** only before Stage 2 has created any DEK. Set `TenantProtection:Directory=false` (and unset the connection string if you like); restart. The ledger was never changed
(the populate is read-only on it). Re-enable later: the populate is idempotent. Do **not** roll the directory back once column encryption has written envelopes.

---

## Stage 2: `TenantEncryption` + `ColumnEncryption` (ADR 0023 P1 and P4)

**Preconditions:** Stage 1 verified; **fresh dumps of the ledger and the directory** (0.2); KEK escrowed; restore drill recently green.

**Configuration** (**every** api, worker and one-shot):

| Key | Value |
| --- | --- |
| `TenantEncryption:Enabled` | `true` |
| `TenantEncryption:Kek` or `:KekFile` | The escrowed KEK. During a rotation also `TenantEncryption:KekPrevious`. |
| `TenantEncryption:DekCacheTtl` | Optional, default `00:05:00`: how long a process keeps a DEK. |
| `TenantProtection:ColumnEncryption` | `true` |
| `TenantProtection:ColumnEncryptionAllowLegacyPlaintext` | leave at the default `true` until the backfill is verified |

**Commands:**

```bash
dotnet FlowLedger.Api.dll --column-encryption-verify --require-complete      # before: exit 3 (plaintext remains) is expected
dotnet FlowLedger.Api.dll --column-encryption-backfill --dry-run             # counts per column; creates no key
dotnet FlowLedger.Api.dll --column-encryption-backfill --tenant <pilot>      # one tenant first; check it in the app
dotnet FlowLedger.Api.dll --column-encryption-backfill [--batch N]           # all tenants; online, resumable; repeat until nothing is "changed meanwhile"
dotnet FlowLedger.Api.dll --column-encryption-verify --require-complete      # must exit 0 (1 = a sample failed to authenticate, 3 = plaintext remains)
```

Then, **only after verify exits 0**, set `TenantProtection:ColumnEncryptionAllowLegacyPlaintext=false` on every host (strict reads: plaintext appearing later is a hard failure).

**Verify:** a raw `SELECT name FROM accounts` shows `e1:1:...` envelopes; the application shows the plaintext names; `--column-encryption-verify` reports `N encrypted, 0 plaintext remaining, failed 0`.

**Monitoring:** `/ready` must read `Healthy` (a `Degraded` body is the `protection-state` check: see [Monitoring](#monitoring)); optimistic-concurrency 409s on accounts/assets/recurring flows can occur once during the backfill (the user retries); `flowledger.rls.unscoped_connections` (the backfill uses the unscoped mode, tag `reason`).

**Safety nets you will see (all rehearsed):**

* `ColumnEncryption=false` while any catalog column holds a full `e1:` envelope: the host **refuses to start** (`TenantProtection:CiphertextGuard=FailClosed`, the default). `CiphertextGuard=Warn` lets it start, logs at Error and makes `/ready` answer **Degraded**. `Off` disables the check.
* `ColumnEncryptionWrite=false` together with `ColumnEncryptionAllowLegacyPlaintext=false`: the host refuses to start.

**Rollback (in this exact order):**

1. `ColumnEncryptionAllowLegacyPlaintext=true` on every host (turn strict reads off first).
2. `TenantProtection:ColumnEncryptionWrite=false` on **every** instance (api, worker); wait until no old instance is left. Reads still open envelopes, new writes are plaintext.
3. `dotnet FlowLedger.Api.dll --column-encryption-decrypt-all --dry-run`, then `--tenant <pilot>`, then all tenants; **repeat until it exits 0** (`3` = ciphertext remains or an envelope failed to authenticate; it never writes a guess).
4. `dotnet FlowLedger.Api.dll --column-encryption-verify --require-decrypted` must exit 0.
5. Only now set `TenantProtection:ColumnEncryption=false` (and remove `ColumnEncryptionWrite`). Restart.

Re-enabling is always allowed: flag back on, backfill again. Restoring the pre-Stage-2 dumps also works but loses everything written since.

---

## Stage 3: blind fingerprint, then transaction text encryption (ADR 0023 P4 follow-ups, #296)

**Preconditions:** Stage 2 verified (strict reads on is fine); **fresh dumps of the ledger and directory** (this is the only road back to a clear fingerprint).

**3a. Blind fingerprint, in two instance-wide stages.** *Every* instance must reach a stage before *any* instance reaches the next, or dedupe breaks across instances.

| Step | Key (every api, worker, one-shot) | Meaning |
| --- | --- | --- |
| 1 | `TenantProtection:BlindFingerprintRead=true` | New rows still written clear; lookups match both forms. Deploy and wait for the roll to finish. |
| 2 | `TenantProtection:BlindFingerprint=true` (keep Read on) | New rows written blind; lookups match both forms. |

```bash
dotnet FlowLedger.Api.dll --fingerprint-backfill --dry-run
dotnet FlowLedger.Api.dll --fingerprint-verify --require-complete    # before: exit 3 expected
dotnet FlowLedger.Api.dll --fingerprint-backfill [--batch N] [--tenant <t>]   # exit 3 = unique collisions: a human must look (the row stays clear)
dotnet FlowLedger.Api.dll --fingerprint-verify --require-complete    # must exit 0
```

A collision means a duplicate row whose blind form already exists; the row is left clear and reported. Resolve it (it is a real duplicate) with the duplicate tools, then rerun.

**3b. Transaction text** (`description`, `merchant_name`, `notes`, `suggested_name`, `tags`, `merged_transactions.snapshot`). The host refuses to start unless `ColumnEncryption` **and** `BlindFingerprint` (write stage) are on, and the backfill refuses while any clear fingerprint remains.

| Key | Value |
| --- | --- |
| `TenantProtection:TransactionTextEncryption` | `true` (every host) |

```bash
dotnet FlowLedger.Api.dll --column-encryption-backfill --dry-run
dotnet FlowLedger.Api.dll --column-encryption-backfill
dotnet FlowLedger.Api.dll --column-encryption-verify --require-complete    # exit 0
```

**3c. Owned-row text** (`transaction_splits.notes`, `asset_valuations.note`; issue #310). These rows have no tenant column, so their tenant is the owner's (the transaction's, the asset's). It needs only `ColumnEncryption` (not the blind fingerprint) and is independent of 3b, but run `--migrate` first (the migration `WidenOwnedTextColumns` widens both columns so a sealed value fits). Turn it on after Stage 2 is verified; it is fine to do it before or after 3b.

| Key | Value |
| --- | --- |
| `TenantProtection:OwnedTextEncryption` | `true` (every host; the host refuses to start with it on and `ColumnEncryption` off) |

```bash
dotnet FlowLedger.Api.dll --column-encryption-backfill --dry-run     # lists transaction_splits.notes and asset_valuations.note with the rows found
dotnet FlowLedger.Api.dll --column-encryption-backfill
dotnet FlowLedger.Api.dll --column-encryption-verify --require-complete    # exit 0
```

**Verify:** a raw `SELECT notes FROM transaction_splits` and `SELECT note FROM asset_valuations` show `e1:` envelopes (or NULL); the split editor and the valuation history show the same notes as before. Nothing in the application searches these columns in SQL (the query guard refuses it while the flag is on), so no search or sort behaviour changes. **Known limits:** `merged_transactions.snapshot` embeds a copy of the dropped transaction's split notes, and is sealed only by 3b (`TransactionTextEncryption`); with 3c on and 3b off, those copies stay in clear inside snapshots. A split's note is bound to its transaction (the split's own id is not stable), so swapping notes between two splits of the same transaction by editing the database directly is not detected.

**Rollback (3c only):** `OwnedTextEncryptionWrite=false` (needs `ColumnEncryptionAllowLegacyPlaintext=true`) on every instance; `--column-encryption-decrypt-all --group owned` until exit 0; `--column-encryption-verify --require-decrypted --group owned` exit 0; then `OwnedTextEncryption=false`. The startup guard refuses a host with the flag off while any owned envelope remains.

**Verify (3a/3b):** `SELECT left(fingerprint,4), count(*) FROM transactions GROUP BY 1` shows only the blind prefixes `b1:` and `b1p:` (any other prefix, including the clear provider-anchored `pid:`, is a clear fingerprint left over: run the backfill again); a raw `description` is an `e1:` envelope; transaction list, sort and text search return the same results as before (search, sort, merchant and tag filters run in memory after decrypt: watch latency for the largest tenant).

**Monitoring:** p95 of `GET /api/transactions` with a search or non-date sort (the in-memory path); `/ready` Healthy; an `Error` log `Protection state inconsistent`.

**Rollback (strict reverse order):**

0. **Owned-row text only:** see the 3c rollback above; independent of the text group.
1. **Text only:** `TransactionTextEncryptionWrite=false` (needs `ColumnEncryptionAllowLegacyPlaintext=true`) on every instance; `--column-encryption-decrypt-all --group text` until exit 0; `--column-encryption-verify --require-decrypted --group text` exit 0; then `TransactionTextEncryption=false`. Core columns stay sealed.
2. **Fingerprint, one stage only:** `BlindFingerprint=false`, `BlindFingerprintRead=true` is safe at any time. **Never** turn both off while `b1:`/`b1p:` rows exist (the host refuses to start).
3. **Full fingerprint rollback = restore the pre-Stage-3 dumps** (ledger and directory together, same moment) into fresh databases, start a host with the **same KEK and directory key**, read data, then cut over. A wrong KEK cannot open anything (rehearsed): the escrow copy is what this step needs.
4. Core columns: the Stage 2 rollback.

---

## Stage 4: row-level security, separate runtime and migrator roles (ADR 0023 P3)

**Preconditions:** Stages 2 and 3 verified; a role plan: a **runtime** role (`LOGIN NOSUPERUSER NOBYPASSRLS`, DML only, no DDL) and a **migrator** role that owns the tables. A superuser or `BYPASSRLS` role skips RLS entirely, so RLS only protects when the application connects as the runtime role.

```sql
CREATE ROLE flowledger_app LOGIN PASSWORD '...' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
GRANT USAGE ON SCHEMA public TO flowledger_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO flowledger_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO flowledger_app;
ALTER DEFAULT PRIVILEGES FOR ROLE <migrator> IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO flowledger_app;
ALTER DEFAULT PRIVILEGES FOR ROLE <migrator> IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO flowledger_app;
```

**Rollout order (rehearsed):**

1. Create the roles; deploy with the flag still off. Set `ConnectionStrings:flowledger-migrator` (the migrator, only `--migrate` uses it: it replaces `flowledger` for that process) and point the compose `migrate` service at it.
2. Set `TenantProtection:RowLevelSecurity=true` and run `dotnet FlowLedger.Api.dll --migrate`: it applies `ENABLE` + `FORCE ROW LEVEL SECURITY` and the `flowledger_tenant_isolation` policy to every tenant table.
3. Point `ConnectionStrings:flowledger` at the runtime role on api, worker and one-shots; restart.
4. **The scheduled backup's restore drill runs as the role in `ConnectionStrings:flowledger`, which is now the runtime role.** It needs `CREATEDB` and the right to `SET session_replication_role` (see 0.2). Rehearsed: as the plain runtime role `POST /api/data/backup-now` fails with `permission denied to create database`, and passes after `ALTER ROLE <runtime> CREATEDB; GRANT SET ON PARAMETER session_replication_role TO <runtime>;`. Preferred: create a dedicated drill role with those two rights and set `ConnectionStrings:flowledger-drill` (see 0.2), leaving the runtime role plain. Fallback: grant the runtime role those two rights (this widens it: `CREATEDB` lets it create databases); otherwise the nightly drill will report failure, so do not leave it silently broken. Check `POST /api/data/backup-now` returns 200 after the switch.

**Verify:** `SELECT count(*) FROM pg_policies WHERE policyname='flowledger_tenant_isolation'` equals the number of tenant tables; connected as the runtime role with no tenant set, `SELECT count(*) FROM transactions` is `0` (fail closed), with `SET app.tenant_id = '<tenant>'` only that tenant's rows show, and `CREATE TABLE` is denied; the application and every one-shot command still work (they use the explicit unscoped session mode).

**Monitoring:** the counter **`flowledger.rls.unscoped_connections`** (meter `FlowLedger.TenantProtection`, tag `reason`). Baseline it in the first week: expected contributors are `--migrate`, backups and the backfills; a **rise during normal request traffic** means a code path is using the unscoped mode and needs a look. Contexts that use it log at Information. Also watch for `permission denied`/zero-row symptoms (a role that does not set the tenant sees nothing).

**Rollback:**

1. Point `ConnectionStrings:flowledger` back at a role that may see all rows (the migrator), restart.
2. Run the checked-in rollback artifact as the table owner (the migration role): [`src/FlowLedger.Infrastructure/Persistence/Rls/tenant-rls.rollback.generated.sql`](../../src/FlowLedger.Infrastructure/Persistence/Rls/tenant-rls.rollback.generated.sql), e.g. `psql "$MIGRATOR_CONNECTION" -v ON_ERROR_STOP=1 -f tenant-rls.rollback.generated.sql`. It is generated from the EF model by `RowLevelSecuritySql.GenerateRollback` (a test fails the build if it drifts) and is idempotent. The equivalent catalog-driven block below ([`scripts/rehearsal/rls-rollback.sql`](../../scripts/rehearsal/rls-rollback.sql), what the rehearsal ran) also works and needs no checkout:

   ```sql
   DO $$
   DECLARE r record;
   BEGIN
     FOR r IN SELECT schemaname, tablename FROM pg_policies WHERE policyname = 'flowledger_tenant_isolation' LOOP
       EXECUTE format('DROP POLICY flowledger_tenant_isolation ON %I.%I', r.schemaname, r.tablename);
       EXECUTE format('ALTER TABLE %I.%I NO FORCE ROW LEVEL SECURITY', r.schemaname, r.tablename);
       EXECUTE format('ALTER TABLE %I.%I DISABLE ROW LEVEL SECURITY', r.schemaname, r.tablename);
     END LOOP;
   END
   $$;
   ```

3. Only then set `TenantProtection:RowLevelSecurity=false`. (With the flag off but forced policies still in place, a role without `BYPASSRLS` sees zero rows.)

Re-enabling is `RowLevelSecurity=true` plus `--migrate` (the policies are idempotent).

---

## Stage 5 (optional): sharding and `--shard-move` (ADR 0023 P5)

Skip this stage unless you need more than one ledger database. With `TenantProtection:Sharding=false` there is exactly one ledger and nothing here applies.

**Preconditions:** Stages 1 to 4 verified (the directory is the routing map and must be on); a database and a **distinct role** per extra shard (startup refuses two shards on the same database or the same user, or a shard that is the directory store).

| Key | Value |
| --- | --- |
| `TenantProtection:Sharding` | `true` (every host) |
| `ConnectionStrings:flowledger` | the **primary** shard (also home of every host-wide table) |
| `ConnectionStrings:flowledger-shard-<name>` | one per extra shard; `<name>` is 1 to 32 chars of `a-z 0-9 _ -`, starting with a letter, never `primary` |
| `ConnectionStrings:flowledger-migrator-shard-<name>` | optional DDL role for that shard, used only by `--migrate` |
| `TenantProtection:ShardCacheSeconds` | default `30`: how long a process caches a tenant's shard; bounds how stale a process can be after a move |

```bash
dotnet FlowLedger.Api.dll --migrate                                   # migrates every shard, each under its own advisory lock
# grant the shard's runtime role DML (as in Stage 4) once the schema exists
dotnet FlowLedger.Api.dll --shard-move <tenantRef-or-tenantId> <shard> --dry-run
dotnet FlowLedger.Api.dll --shard-move <tenantRef-or-tenantId> <shard> [--fence-wait-seconds N]
```

`--shard-move` exit codes: `0` done, `1` failure (the tenant stays fenced if it failed after the fence: **re-run the same command to resume**), `2` sharding or directory off, `3` aborted and rolled back (verification mismatch or a write got through the fence: retry with a longer `--fence-wait-seconds`), `4` refused, nothing changed (also bad usage). A running sync for that tenant refuses the move untouched; retry when it ends.

**Verify:** row counts of the tenant on the target equal what the source held (the tool verifies per-table counts and hashes in one transaction) and the source holds none; the tenant reads through the application (ciphertext moves verbatim, same AAD); `/ready` is OK only when **every** shard is reachable and fully migrated; the scheduled backup writes one verified snapshot and drill per shard.

**Monitoring:** `/ready` naming a lagging shard; `TenantMovingException` / `UnknownShardException` in the logs; the move audit events `shard.move.*`.

**Rollback:** `--shard-move <tenant> primary` for every tenant on another shard (the move tool is symmetric), confirm each shard other than `primary` holds no tenant rows, then `TenantProtection:Sharding=false`. A tenant whose shard has no connection string fails closed. Restore the directory and every shard from the **same** backup cycle, never mixed.

---

## Stage 6: the operator setup wizard (`/setup`)

**Preconditions:** the stages you intend to keep are verified; `Signup:PublicBaseUrl` decided.

The wizard is for the household owner only (everyone else gets 403) and `Setup:Enabled=false` hides it (404). It stores and verifies, with read-only calls, the public address, the keys, SMTP, Turnstile, the social providers and Stripe, and shows the redirect URIs and webhook URL to register. **Its mode switch only gates**: `PUT /api/setup/mode` refuses `Open`/`Enabled` (a 4xx, rehearsed) until the prerequisites are verified; the actual modes are still set in your environment (see [setup-wizard.md](setup-wizard.md): values for the web host and for several hosts are "environment" fields you paste into your compose/secret store).

Not sure which wizard step comes next? The onboarding hub (`/setup/hub`) lists every step and rehearsal in order with its status and one button for the next action; [runbook-index.md](runbook-index.md) maps each workflow to its wizard step, command and document.

Operator-only inputs in this stage: **Stripe test keys** (`sk_test_...`; a live key is refused until you type `USE LIVE KEYS`), **SMTP**, **Turnstile**, the **OAuth apps** (registered by you in each console). Verification touches real providers read-only; a rehearsal cannot do it, so you verify each step once, for real, in the wizard.

**Rollback:** every value can be cleared; `Closed` and `Disabled` are always accepted by the gate. If a saved wizard value ever stops the API from starting, set `Setup__IgnorePersisted=true` or override the single value in the environment (for billing, `Billing__Mode=Disabled`).

---

## Stage 7: pin `Tenancy:LegacyOwnerIssuer` BEFORE enabling sign-up

> Issue #307 lists this last; the code says it must come **first**. With `Tenancy:LegacyOwnerSubject` / `LegacyOwnerEmail` set and **no issuer pin**, a login from
> *any* issuer whose subject or **verified email** matches adopts the household tenant. Open sign-up admits Google/Apple logins whose emails are verified by those
> providers, so a stranger who controls an address equal to your `LegacyOwnerEmail` at a different provider would land inside your household. The rehearsal
> demonstrates the takeover without the pin and the denial with it.

**Configuration** (api, worker **and web**: `TenancySettings` is shared by all three):

| Key | Value |
| --- | --- |
| `Tenancy:LegacyOwnerIssuer` (`Tenancy__LegacyOwnerIssuer`) | The exact issuer string of **your** identity provider. The comparison is **ordinal**: copy it from your own row, `SELECT DISTINCT issuer FROM app_users WHERE tenant_id = '<household>'`, not from memory. |
| `Tenancy:LegacyOwnerSubject` and/or `Tenancy:LegacyOwnerEmail` | Already set for the household (multi-user setup). |

**Verify:** log in as yourself (still the household); `POST /api/users/resolve` with a *different* issuer and your verified email returns `isHousehold=false` and its own tenant id.

**Rollback:** unset the key (it narrows adoption only; nothing is stored). Do not do that while sign-up is not Closed.

---

## Stage 8: `Signup:Mode=Invite`, then `Open`

**Preconditions:** Stage 7 done; the wizard shows Public address, Keys and SMTP verified (Invite) and Turnstile (Open); `ConnectionStrings:identity` (a separate identity database; startup fails if it equals the ledger); `Signup:PublicBaseUrl`; a real SMTP sender; `Tenancy:TrustUnverifiedEmail` **not** true (refused while sign-up is on). All of [public-signup.md](public-signup.md) applies.

| Key (set on **web and api**) | Value |
| --- | --- |
| `Signup:Mode` | `Invite` first; `Open` last. `Closed` is the default. This is not `Auth:SignUp:Mode`. |
| `Signup:AllowedEmails:0..`, `Signup:AllowedEmailDomains:0..` | Who may create a tenant in Invite mode (a **verified** email only). |
| `Signup:Captcha:Provider=turnstile`, `Signup:Captcha:SiteKey`, `SecretKey` / `SecretKeyFile` | Required for `Open`. |
| `Email:Smtp:*` | See [public-signup.md](public-signup.md). |
| `Api:TenantSigningKey` (`Api__TenantSigningKey`, **api and web, same value**) | **Required as soon as `Signup:Mode` is not `Closed`**: the api refuses to start otherwise ("A signed tenant assertion is required", rehearsed). At least 32 characters, different from `Api:Key`. |

**Verify (Invite):** an invited address with a **verified** email gets its own tenant; an invited address with an unverified email, and any other address, get `403` from `POST /api/users/resolve` (rehearsed). Then invite a few real people, confirm each completes sign-up and sees an empty ledger of their own.
**Verify (Open):** a verified login of any address gets its own tenant.

**Monitoring:** the per-address / per-IP email throttle (`Signup:Throttle:*`); new tenant creation rate (`tenants` rows per day); `403` rate on `/api/users/resolve`; 429 on the account endpoints; backup run duration (more tenants, bigger drill).

**Rollback:** `Signup:Mode=Invite`, then unset (Closed), on web **and** api. Existing tenants and sessions are unaffected; new sign-ups stop. Billable provisioning (Quiltt) is blocked for non-household tenants while `Open` unless `Quiltt:AllowOpenSignupTenants=true`.

---

## Stage 9: billing

> Keys below are those of the merged #309 / #321 change; the rehearsal ran with them (billing on and off, placeholders only).

**Preconditions:** Stage 1 (the directory holds the billing tables: `Billing:Mode=Enabled` without `TenantProtection:Directory=true` stops the host, rehearsed), Stage 7 (pin) done,
Stripe verified in the wizard in **test mode**, products/prices/portal/webhook created by you and **Stripe Tax registration** done (operator-only list above).

| Key | Value |
| --- | --- |
| `Billing:Mode` | `Enabled`, on the **api AND the web host** (`Billing__Mode=Enabled` on both): the web app reads the same key to show Subscription; a mismatch is safe but hides the page. |
| `Billing:Stripe:SecretKey`, `WebhookSecret` | Secrets: environment or file, never `appsettings.json`. |
| `Billing:Stripe:SuccessUrl`, `CancelUrl`, `PortalReturnUrl` | Absolute http(s) URLs. |
| `Billing:Stripe:AutomaticTax` | Default `true` (#309). It needs Stripe Tax enabled, an origin address and your registrations in the Stripe dashboard. |
| `Billing:BasePlan:PriceId`, `Billing:AddOns:N:PriceId`, `Billing:Packages:N:PriceId` | One distinct Stripe price per item: add-on `tax`, packages `business` and `premium`, plus the base plan. The wizard's price field takes `id=price` pairs for add-ons and packages. |
| `Billing:Connectivity:PriceId` | Required whenever `Billing:Connectivity:Included=false` **or** `Billing:Connectivity:Standalone=true` (shipped true). |
| `Billing:Licence:AccrualMode` | (shipped default, #309) `Monthly` or `ContinuousYear`; `MonthsPerTrain` 12. |

**Order:** test mode end to end (Stripe CLI `stripe listen`, test card `4242 4242 4242 4242`) with sign-up `Invite`; then live keys (typed confirmation in the wizard) and, last, sign-up `Open`.

**Verify:** `GET /api/billing/status` returns 200 for a signed-in tenant (the route exists only while Enabled, 404 otherwise: rehearsed); a tenant with no connectivity subscription gets `402 subscription_required` when linking a bank; the webhook endpoint returns 401 for an unsigned post.

**Monitoring:** webhook 401/500 rates, `billing_events` growth, the margin report (`GET /api/billing/margin`).

**Rollback:** `Billing:Mode=Disabled` on api and web: every feature on, no billing route (404, rehearsed), nothing stored or called. Data is never deleted.

---

## One-command rollout (`--rollout`, issue #338)

The migrate and backfill commands of Stages 1 to 3 can be driven by one orchestrator. It runs only the stages whose flag is already on (`TenantProtection:Directory`, `:ColumnEncryption`, `:BlindFingerprint` or `:BlindFingerprintRead`) and never edits configuration, so the stage-by-stage flag order above still applies.

```bash
dotnet FlowLedger.Api.dll --rollout                      # plan: preflight + dry runs; changes nothing
dotnet FlowLedger.Api.dll --rollout --apply --snapshot   # verified snapshot, then migrate, populate, backfill, each followed by its verify
```

* **Preflight** blocks (exit 3, nothing changed) unless the newest backup run is Ok, its restore drill passed and it finished within the last 60 minutes (`--max-backup-age-minutes N`), and every stage's dry run exits 0.
* **Apply** stops at the first failing stage or verify (exit 1); re-run the same command to resume, because each underlying command is idempotent.
* **Rollback artifact**: `rollout-<utc>.json` and `.md` in `--artifact-dir` (default `./rollout-artifacts`), written before the first change and refreshed after every stage. It names the snapshot to restore and the undo for each stage, in reverse order.
* **Wizard**: the *Data rollout* step shows the last recorded status (`ok`, `planned`, `blocked`, `failed`); it is read-only and never gates the wizard.

---

## Key rotation and crypto-shred (operations, ADR 0023 P6)

All three need `TenantEncryption:Enabled` and `TenantProtection:Directory` (otherwise exit 2).

* **`--key-rotate-kek [--dry-run]`:** set the new KEK as `TenantEncryption:Kek` and the old one as `KekPrevious`, run it; it rewraps every tenant's DEKs. Exit `3` while any DEK is still on another KEK or one could not be unwrapped. **Keep the old KEK until it reports 0 remaining and the new one is escrowed.** Rollback = rotate back with the roles swapped.
* **`--key-rotate-dek <tenant> [--resume] [--dry-run] [--batch N]`:** a new DEK version and an online re-encrypt of that tenant (every shard). Running processes keep sealing under the previous version for up to `TenantEncryption:DekCacheTtl`: rerun with `--resume` after that window. Exit `3` while envelopes remain on an older version.
* **`--tenant-crypto-shred <tenant> [--confirm <token>]`:** irreversible. Without `--confirm` it changes nothing, prints the tenant-bound token and exits `4`. Refuses the household tenant. Offboard or suspend the tenant first so nothing writes during the shred; restart other processes to drop cached DEKs. With column encryption **off** it erases the live rows but backups stay readable (the command warns).

## Monitoring

| Signal | Where | Meaning |
| --- | --- | --- |
| `/ready` body `Degraded` | the `protection-state` check | Ciphertext or blind fingerprints present with their flag off (`CiphertextGuard=Warn`), logged at Error as `Protection state inconsistent: ...`. **`Degraded` is HTTP 200**: alert on the body or the log, not the status code. `curl -H 'Accept: application/json' /ready` names the check (`{"status":"Degraded","checks":[{"name":"protection-state","status":"Degraded"},...]}`); the reason stays in the Error log. `FailClosed` (default) refuses to start instead. |
| `/ready` 503 | readiness | Postgres (every shard) not reachable or not fully migrated. |
| `flowledger.rls.unscoped_connections{reason}` | meter `FlowLedger.TenantProtection` | Counted RLS-unscoped sessions. Baseline it; investigate a rise under request traffic. |
| `flowledger.backup.runs{outcome,stage}` | backup job | `outcome="failure"`: the snapshot, drill (`stage="drill"`) or off-site copy failed. After Stage 4 a drill failure usually means the drill role (`ConnectionStrings:flowledger-drill`, else the runtime role) lacks `CREATEDB` / `SET session_replication_role`. |
| Audit events | `audit_events` | `column-encryption.backfill`, `.decrypt-all`, `.reencrypt`, `key.kek-rotate`, `tenant.crypto-shred.*`, `shard.move.*`, `setup.*`, `tenant.offboard`, `dek.unwrap`. |

## Order at a glance

| # | Stage | Flags / commands | Roll back by |
| --- | --- | --- | --- |
| 0 | keys, backup, drill, duplicate tenant | `backup-now`, pre-flight SQL, `POST /api/data/tenants/{id}/offboard` | restore the snapshot |
| 1 | directory | `Directory`, `--migrate`, `--directory-populate` | `Directory=false` (before Stage 2 only) |
| 2 | column encryption | `TenantEncryption`, `ColumnEncryption`, `--column-encryption-backfill/verify` | strict off, `Write=false`, `decrypt-all`, `verify --require-decrypted`, flag off |
| 3 | fingerprint, text, owned text | `BlindFingerprintRead` then `BlindFingerprint`, `--fingerprint-*`, `TransactionTextEncryption`, `OwnedTextEncryption` | owned (`--group owned`) and text (`--group text`) first, fingerprint to read stage, or restore pre-3 dumps |
| 4 | RLS | `RowLevelSecurity`, `flowledger-migrator`, runtime role | runtime role back, rollback SQL, flag off |
| 5 | sharding (optional) | `Sharding`, `flowledger-shard-<n>`, `--shard-move` | move every tenant back, flag off |
| 6 | setup wizard | `/setup` | clear values; `Closed`/`Disabled` |
| 7 | pin the IdP issuer | `Tenancy:LegacyOwnerIssuer` | unset (only while sign-up is Closed) |
| 8 | sign-up | `Signup:Mode=Invite` then `Open` (web + api) | back to Invite, then Closed |
| 9 | billing | `Billing:Mode=Enabled` (api + web) | `Billing:Mode=Disabled` |
