# ADR 0023 addendum: P4 column encryption and online backfill (issue #281)

Status: implemented behind `TenantProtection:ColumnEncryption` (default false). The follow-up to #294 adds the rollback command with a
startup guard and the blind transaction fingerprint groundwork (`TenantProtection:BlindFingerprint`, default false); see the sections below. With the flag off no interceptor is registered, no query is
inspected and no key is touched; the only artifact that exists with the flag off is a metadata-only column widening migration
(`WidenEncryptedColumns`). Existing plaintext is never modified except by the explicit backfill command.
Applies to [ADR 0023](0023-tenant-data-protection.md), phase P4; builds on the [P1](0023-p1-envelope-encryption-addendum.md),
[P2](0023-p2-directory-store-addendum.md) and [P3](0023-p3-row-level-security-addendum.md) addenda. The per-column decisions live in
[column-encryption-inventory.md](../security/column-encryption-inventory.md).

## Scope: what is encrypted, and what deliberately is not

The inventory classifies every free-text column of every tenant table. This release encrypts the columns that **no SQL query reads**:
`accounts.name`, `accounts.external_account_ref`, `assets.serial_number`, `assets.notes`, `recurring_flows.counterparty`,
`sheet_bills.payer|service|account_ref|match_text`.

The headline transaction text (`description`, `merchant_name`, `notes`, `suggested_name`, `tags`) is **not** encrypted here, on purpose,
and the brief's own rule ("if a column cannot be encrypted without breaking a feature, leave it plaintext and say so") applies:

* four SQL sites sort, filter, group or project it (`TransactionRepository`, `EfBreakdownStore`, `EfTransactionAggregateStore`, the
  `DuplicateStore` snapshot insert), and moving them in memory is a behaviour and performance change that deserves its own PR and review;
* `TransactionFingerprint` is `account|date|amount|UPPERCASED DESCRIPTION` in clear, under a unique index. Encrypting the description while
  that stays would protect nothing. The fingerprint must become a keyed HMAC (blind index) in the same release, which is a re-key of every
  transaction and a change to the two producers (import and sync).

Provider credentials are not ledger columns (SimpleFIN access URL and MX keys are host configuration; integration and Home Assistant
secrets are already `SecretBox` v2; the raw archive is object storage). They are listed as `sealed-already` and move to the tenant DEK with
rotation (P6).

## Design calls

1. **Why interceptors, not `ValueConverter`s.** P1 supplied `EnvelopeValueConverters.ForString(cipher, Func<EncryptionContext>)`. A converter
   is built once per property and runs with no entity in hand, so it cannot know the row id of the value it is converting in a batched save,
   a projection or a materialization; a tenant ambient scope alone is not enough because the AAD binds the row. The ambient mechanism is
   therefore entity level:
   * **write**: `ColumnEncryptionSaveInterceptor` runs in `SavingChanges`, walks the change tracker, and swaps each Added or Modified
     catalog property for its envelope, using that entry's own tenant, table, column and primary key. After the save (or on failure,
     cancellation or a retry) the plaintext is put back on the entity and, after a successful save, into the original-values snapshot;
   * **read**: `ColumnDecryptionMaterializationInterceptor` (an `IMaterializationInterceptor`) opens the columns right after EF populates
     the entity, using the row that was just read;
   * **query**: `EncryptedColumnQueryGuard` (an `IQueryExpressionInterceptor`) throws when a LINQ expression other than a null check mentions
     an encrypted property, so ciphertext can never be compared, sorted, grouped, summed or projected unnoticed.
   `EnvelopeValueConverters` stays (P1, unchanged); it is just not the attach point.
2. **Row id** is the primary key minus the tenant, in "D" format for Guids, joined with `|` for composite keys. The backfill uses the same
   form. A column catalog entry whose owner has no client assigned key, no `TenantId`, or no tenant query filter fails the model gate.
3. **AAD constraints (hard).** Because the AAD contains tenant id, table, column and row id, any operation that rewrites `tenant_id`, `id`,
   a table name or a column name breaks decryption of that row. That includes a future P2 directory-key re-key (`ledger_tenant_id`
   migration): it must decrypt and re-encrypt the catalog columns in the same transaction as the id rewrite. A bad migration or SQL that
   copies ciphertext between rows or tenants fails authentication; that is the intended protection and is tested.
4. **Round trip hazards found by reading the code.**
   * `SyncConflictResolver` calls `GetDatabaseValuesAsync` on an `Account` entry; those values are ciphertext, but the resolver only copies
     the version token and the user-locked account type, never the name. The save interceptor additionally refuses to double seal: if a
     property already holds an envelope that opens under this row's context it is treated as that plaintext. Both are covered by a test that
     forces a real concurrency conflict.
   * `Load, then save with no edit` issues no UPDATE and does not change `xmin` (the snapshot holds plaintext). Editing an unrelated column
     does not rewrite the encrypted one (only modified properties are sealed). A failed save leaves plaintext on the entity.
5. **Legacy plaintext.** `TenantProtection:ColumnEncryptionAllowLegacyPlaintext` (default true while the flag is on) lets reads accept
   values that are not envelopes. An edited row is rewritten as an envelope. When `--column-encryption-verify` reports zero plaintext, set it
   false so that plaintext appearing later is a hard failure. A value that does not start with `e1:` is the only thing treated as legacy: an
   `e1:` value that fails to authenticate always throws, in either mode.
6. **Column width.** An envelope is `e1:{n}:` plus base64 of 12 nonce bytes, 16 tag bytes and the UTF-8 text. Postgres `varchar(n)` counts
   characters, so the worst case is 4 characters per plaintext character plus 64. `EncryptedColumnCatalog.SealedLength` widens the model
   limits; the application's own validation limits are unchanged and a test proves a worst-case envelope fits. Widening a varchar is
   metadata only in Postgres; the migration has an intentionally empty `Down` (narrowing could truncate sealed values) and is recorded in the
   irreversible list. `DestructiveMigrationGuard` previously flagged any `ColumnType` text change as narrowing, even `varchar(200)` to
   `varchar(864)`; it now recognises a same-type widening as safe (unit tested, narrowing and retyping still flagged).
7. **Export.** Whole-database snapshots and backups are raw table copies and stay ciphertext (a stolen backup remains protected, a restore
   with the same keys reads it back). A tenant export bundle is for the user, so `ColumnExportDecryptor` rewrites the encrypted CSV columns
   as plaintext before the manifest hash is computed.
8. **Key creation.** `Encrypt` creates a tenant's first DEK. The backfill dry run and the verify command never call it, and a test asserts the
   key store stays empty. The flag requires `TenantEncryption:Enabled` (host refuses to start otherwise) and, through P1, a durable key store
   (the P2 directory) or the cipher cannot be resolved.

## Backfill and verify

Commands of the Api host (no web server), same pattern as `--migrate` and `--directory-populate`:

```
dotnet FlowLedger.Api.dll --column-encryption-backfill [--dry-run] [--batch N] [--tenant GUID]
dotnet FlowLedger.Api.dll --column-encryption-verify   [--sample N] [--tenant GUID] [--require-complete]
```

* **Online**: no table lock; each row is one `UPDATE ... WHERE tenant_id = @t AND id = @k AND column = @old`. A compare-and-swap, so a row
  edited by the application in the meantime is skipped (reported as "changed meanwhile") and the next run takes it. The update bumps
  `xmin`, so a user whose edit started before the backfill touched that row can get one optimistic-concurrency 409 and must retry.
* **Batched and resumable**: keyset pages ordered by `(tenant_id, id)`, default 500. Idempotent: rows already holding an envelope are never
  selected, so an interrupted run or a re-run simply finds what is left. A test cancels mid-run and resumes.
* **Progress is durable**: one `column-encryption.backfill` audit event per batch (table, column, count, last tenant and id).
* **Unscoped**: the connection uses the explicit RLS unscoped mode, counted by the `flowledger.rls.unscoped_connections` meter.
* **Per tenant key**: each row is sealed under its own tenant's DEK (created on first encrypt); `--tenant` limits a run to one tenant (pilot).
* **Verify** counts plaintext left, counts envelopes, decrypts a random sample and exits 1 if any sample fails to authenticate; with
  `--require-complete` it exits 3 while plaintext remains.
* Never run against production by this change. Dry run first, one tenant next, then all, then verify, then switch legacy tolerance off.

## Rollback

**Rule: switching `TenantProtection:ColumnEncryption` off is only safe after `--column-encryption-decrypt-all` has verified that 0 ciphertext remains.**
With the flag off no interceptor runs, so an application that finds an `e1:` envelope in `accounts.name` shows it as the name and writes plaintext
next to it. Two things now enforce the rule instead of leaving it to memory: the rollback command and a startup guard.

```
dotnet FlowLedger.Api.dll --column-encryption-decrypt-all [--dry-run] [--batch N] [--tenant GUID]
dotnet FlowLedger.Api.dll --column-encryption-verify --require-decrypted     # exit 3 while any envelope remains
```

`decrypt-all` is the inverse of the backfill and has the same properties: **online** (no table lock, one compare-and-swap `UPDATE ... WHERE
column = @envelope` per row, so a row edited meanwhile is skipped and reported, never overwritten), **keyset** pages ordered by `(tenant_id, id)`,
**idempotent** (only `e1:` rows are selected; a rerun finds what is left), **resumable** (interrupt and rerun), **audited** (one
`column-encryption.decrypt-all` audit event per batch), **RLS unscoped** (explicit unscoped connection, counted by the meter), and **never creates a
key**: it only calls `Decrypt`, which opens an existing DEK or fails. An envelope that does not authenticate (tampered, moved, or a tenant whose key
is gone) is left exactly as it is, counted as `failed to authenticate`, and keeps the exit code at 3; decrypt-all never writes a guess. `--dry-run`
reads and counts only. The command needs `TenantEncryption:Enabled` (KEK and key store) but **not** `TenantProtection:ColumnEncryption`, so it also
works on a host whose flag was already switched off by mistake. It exits 0 only when no ciphertext remains in the catalog columns.

### Runbook (one tenant first, then all)

1. **Keep reads tolerant.** On every instance `TenantProtection:ColumnEncryptionAllowLegacyPlaintext` must be `true` (the default). If strict reads were
   switched on after the forward backfill, turn them off first: in strict mode the reader calls `Decrypt` on plaintext and fails, so every row
   decrypt-all rewrites would become unreadable until the flag is off.
2. **Stop writing ciphertext, keep reading it.** Deploy `TenantProtection:ColumnEncryptionWrite=false` (with `ColumnEncryption=true` still on) to **every**
   instance, API and worker. Reads still open envelopes; new and edited rows are now stored as plaintext. Without this step decrypt-all can never
   converge, because the running application keeps sealing the rows it saves. Wait until no old instance is left (rolling deploys finish).
   The host refuses to start with `ColumnEncryptionWrite=false` and `ColumnEncryptionAllowLegacyPlaintext=false` (that combination would make every
   row written during the rollback unreadable), which is what makes step 1 enforced rather than advisory.
3. **Dry run.** `--column-encryption-decrypt-all --dry-run`: the counts per column are what will be rewritten; nothing is written.
4. **Pilot.** `--column-encryption-decrypt-all --tenant <guid>`, then check that tenant in the application.
5. **All tenants.** `--column-encryption-decrypt-all` (`--batch` to throttle). A nonzero `changed meanwhile` is normal; **repeat the command until it
   reports `ciphertext remaining 0` for every column and exits 0.**
6. **Verify.** `--column-encryption-verify --require-decrypted` must exit 0 (0 envelopes in every catalog column).
7. **Only now switch `TenantProtection:ColumnEncryption` off** (and remove `ColumnEncryptionWrite`). Restart.

The guard below is the safety net for skipping step 6. Restoring a backup taken before the backfill also works but loses everything written since.
Re-enabling is always allowed: set the flag back on (`ColumnEncryptionWrite` true) and run the forward backfill again.

### Startup guard (fail closed)

`ProtectionStateGuardService` is registered next to the data-environment guard (after the migration service, in the Api and the Worker). When
`TenantProtection:ColumnEncryption` is **off** it asks, over an RLS-unscoped connection, whether any catalog column still holds a full envelope
(Postgres regex `^e1:[0-9]+:[A-Za-z0-9+/]+={0,2}$`, not the `e1:` prefix, so an asset note or account name that merely starts with "e1:" can never stop a
host that never enabled protection; one `EXISTS` per column, each stops at the first hit; with the flag on nothing is queried for it). If one does:

* **Default, `TenantProtection:CiphertextGuard=FailClosed`: the host refuses to start**, with a message naming the columns and the way out (run
  decrypt-all until 0 remain, or set the flag back on). A host that serves ciphertext as names and writes plaintext beside it is worse than a
  host that is down, and the failure is immediate and obvious instead of silent data corruption.
* `Warn`: the host starts, logs each finding at Error, and the new `protection-state` readiness check reports **Degraded** on `/ready`. Use it only to
  keep an instance up while you run the rollback command.
* `Off`: no check.

An inconclusive check (database unreachable, statement timeout of 30 s) logs a warning and lets the host start; the postgres readiness check still
gates traffic. The command hosts (`--column-encryption-*`, `--fingerprint-*`) `Build` but never `Run`, so hosted services do not start there and the
guard cannot block the command that fixes the state. A deployment that never enabled protection pays a handful of cheap scans at start (the
catalog tables, plus `transactions` and `merged_transactions` for the fingerprint check); set `CiphertextGuard=Off` only if that matters.

## Blind transaction fingerprint (follow-up)

`TransactionFingerprint` was `account|date|amount|UPPERCASED DESCRIPTION` in clear under the unique index `(tenant_id, fingerprint)`, so the
description of every transaction leaked from a column no encryption touched. This follow-up replaces what is **stored** with a keyed hash and leaves
the transaction text itself for the redesign tracked in [#296](https://github.com/JerrettDavis/FlowLedger/issues/296) (see the inventory).

**Form.** `b1:` + lower-case hex `HMAC-SHA256` of the clear fingerprint (`b1p:` + hex when it is provider anchored, `pid:...`, so the
duplicate detector still tells bank-identified rows from description-only ones; `TransactionFingerprint.IsProviderAnchored` replaces the old
`StartsWith("pid:")`). The key is the per-tenant blind index key (`IBlindIndexer`, HKDF from the tenant's oldest DEK, so it survives DEK rotation) with the
label `transactions.fingerprint`, shared with `merged_transactions` so a tombstone equals the row it was cut from. The hash is byte exact
(`IBlindIndexer.ComputeExact`, new): `Compute` folds case and Unicode, and provider ids are case sensitive, so folding would wrongly dedupe two
real transactions. The column is unchanged (`varchar(512)` holds 67 characters), so there is **no migration**, and the unique index stays as it is.

**Producers and every use** (all go through `IFingerprintProtector`, which is the identity while the feature is off):

| Site | Behaviour |
| --- | --- |
| CSV import (`ImportTransactionsHandler`) | In-file occurrence counting stays on the clear value in memory. The stored value is `Stored(...)`; the database lookup (`GetExistingFingerprintsAsync`) is asked for every form of both the id-anchored fingerprint and its description-based legacy twin, and a row is a duplicate when any form exists. |
| Provider sync (`FinancialSyncService`) | Per-page de-duplication keys on the clear value; existing rows are loaded by any form and mapped back to it (a transaction stored in both forms is tolerated, never an exception); tombstones are matched by any form; `seenPending` holds all forms so a hold reported in the other form is not retired as stale; a settled pending row adopts the stored form. |
| Pending reconciliation (`PendingSettlement`) | Receives the all-forms `seenPending` set. |
| Duplicate merge (`DuplicateStore`) | Stores whatever form the dropped row had; the tombstone lookup matches either. |
| Duplicate detection / suggestions | `IsProviderAnchored`. |
| Transaction DTO | The fingerprint value is returned as stored (a hash once converted). |

**Rollout stages** (every instance must reach a stage before any instance reaches the next; this is what makes dedupe safe across instances):

1. `TenantProtection:BlindFingerprintRead=true`: new rows are still written clear, but every lookup matches both forms.
2. `TenantProtection:BlindFingerprint=true`: new rows are written blind; lookups still match both forms. (The write flag implies reading both.)
3. `--fingerprint-backfill [--dry-run] [--batch N] [--tenant GUID]` converts the existing rows and tombstones; `--fingerprint-verify --require-complete`
   exits 3 while clear fingerprints remain. Same mechanics as the column backfill (online, keyset, compare-and-swap, idempotent, resumable, audited, RLS
   unscoped). A dry run computes no hash and so creates no key. A row whose blind form already exists (a duplicate that slipped in) hits the unique
   index: it is counted as a collision, left clear, and the run goes on; the command exits 3 so a human looks.

Both flags need `TenantEncryption:Enabled` (the host refuses to start otherwise); with both off no key is touched and nothing changes.

**Rollback.** The hash is one way: a blind fingerprint cannot be turned back into the clear text from the database. Therefore:

* Going from stage 2 back to stage 1 is safe at any time (rows already written blind still match).
* **Never turn both flags off while `b1:`/`b1p:` rows exist**: lookups would only look for the clear form, miss the blind rows, and re-importing a
  file would duplicate them. The same startup guard enforces it: with both flags off and any blind fingerprint present the host refuses to start
  (message: set `BlindFingerprintRead` back on). The cost of leaving `BlindFingerprintRead=true` forever is one HMAC per candidate row.
* A clear fingerprint can be restored only from a backup, or by recomputing it from the transaction fields (account, date, amount, description),
  which loses the occurrence suffix and the provider id; there is deliberately no command for that.

## Transaction text encryption (issue #296)

`TenantProtection:TransactionTextEncryption` (default false) adds the `TransactionText` group of the catalog: `transactions.description|merchant_name|notes|
suggested_name|tags` and `merged_transactions.snapshot`. The per-column decisions, the redesign of every SQL site and the measured limits are in the
[inventory](../security/column-encryption-inventory.md#transaction-text-issue-296); this section is the operational contract.

* **Prerequisites, enforced three times.** The host refuses to start with the flag on unless `ColumnEncryption` is on and `BlindFingerprint` (the write stage,
  not the read stage) is on. `--column-encryption-backfill` throws while any clear fingerprint remains in `transactions` or `merged_transactions`
  (`--fingerprint-verify --require-complete` must exit 0 first), because the clear fingerprint is `account|date|amount|DESCRIPTION`. The startup guard reports clear
  fingerprints with the flag on, and envelopes in the text columns with it off.
* **Independent of the core flag.** With the text flag off the group is inactive: no interceptor touches the columns, the query guard lets SQL use them, and the
  stores keep their SQL queries. `ColumnEncryption` alone behaves exactly as before.
* **Reads in memory.** Text search, text sort, the merchant and tag filters and groupings, and the merchant aggregation stream lean rows (a projection, not the
  entity) over the plaintext-filtered query and open only the columns they need, each under its own row context. `StoredText.Of(column)` is the single sanctioned way
  to name an encrypted column in a query (a final projection); the guard rejects every other mention, so a new SQL use of these columns fails the build's tests.
* **Rollback of one flag.** `TenantProtection:TransactionTextEncryptionWrite=false` (needs `ColumnEncryptionAllowLegacyPlaintext=true`) keeps reading envelopes but
  stops sealing the text group only; then `--column-encryption-decrypt-all --group text` and `--column-encryption-verify --require-decrypted --group text` (exit 0)
  and finally the text flag off. The core columns stay sealed. The global `ColumnEncryptionWrite=false` and a decrypt-all without `--group` still cover every group.
* **Key cache.** Decrypting a list needs a DEK lookup per value, so `TenantKeyManager.Get` now serves a DEK inside its cache lifetime
  (`TenantEncryption:DekCacheTtl`, default 5 minutes) without asking the key store (a directory database round trip), and `Current` remembers the newest version for
  the same window. This is the documented P6 behaviour made true for reads: a process keeps using a cached or destroyed DEK for up to the TTL (restart for an
  immediate crypto-shred), and keeps sealing under the previous version for up to the TTL after a rotation elsewhere (run `--resume` after the window).
* **Plaintext limits.** The old `varchar(500|300|2000|300|500)` limits were the only length check on these columns (the domain bounds the notes only). The columns are now
  wide enough for an envelope, so a value somewhat over the old limit is stored instead of rejected, flag on or off; an absurdly long value still fails at the column.
* **Owned rows (issue #310).** `transaction_splits.notes` and `asset_valuations.note` are the `OwnedText` group (`TenantProtection:OwnedTextEncryption`, write switch `OwnedTextEncryptionWrite`, CLI `--group owned`): the tenant is the owner's, found by the interceptors; see "Owned row text" in the inventory. Other plaintext rows keep the decisions of the inventory.

## Test gates

* `ColumnEncryptionModelTests` (no database): catalog resolves against the EF model; every string column of every tenant table is classified in
  the inventory and the inventory's `encrypt` rows equal the catalog; model widths hold a worst-case envelope; the query guard rejects Where,
  Contains, OrderBy, ThenBy, GroupBy, Distinct, projections, Max and `EF.Property` on an encrypted column and allows null checks.
* `ColumnEncryptionIntegrationTests` (Postgres): round trip for every entity kind, flag-off identity, per-row ciphertext, cross-tenant and
  cross-row transplant, tamper, legacy tolerant versus strict, no-op save, unrelated-column save, failed save, forced concurrency conflict,
  export decryption, backfill dry run (no key), backfill, idempotence, resume, per-tenant limit, verify.
* `FLOWLEDGER_TEST_COLUMN_ENCRYPTION=1` runs the existing Infrastructure and Api suites with the flag on (legacy plaintext tolerated). The Api suite now really takes it
  (the harness silences EF's many-service-providers warning for test hosts, which used to fail 18 unrelated tests).
* `FLOWLEDGER_TEST_TRANSACTION_TEXT=1` adds the transaction text group on top (it implies the column flag and the blind fingerprint) for the Infrastructure and Api suites.
  `TransactionTextEncryptionTests` (Postgres): envelopes at rest for every text column, cross tenant, cross row and cross column transplant, flag on versus off parity over
  a seeded dataset (about 430 comparisons: search, every sort and direction, paging, keyset walks, counts, breakdown filters and groupings, totals, daily, top, aggregates),
  backfill refusal on clear fingerprints, dry run without keys, interrupted resume, verify, decrypt-all, reencrypt coverage, merge snapshot sealing and retention blanking,
  tenant export, startup guard, text-only rollback, and a perf sanity run on a large tenant (`FLOWLEDGER_TEST_TEXT_PERF_ROWS`, default 20000).
  `ColumnEncryptionModelTests` covers the group split, the guard on every SQL shape over the text columns and the `StoredText` marker.
* `ColumnEncryptionRollbackTests` (Postgres): decrypt-all round trip (the app reads the original plaintext with the flag off), idempotence, dry run, one
  audit event per batch, never creates a key and leaves an unauthenticated envelope untouched, a tampered envelope left while the rest decrypts, one
  tenant, resume after interruption, write-off mode, and the guard (findings, silent when on, fail closed, warn plus Degraded readiness, silent when clean).
* `BlindFingerprintTests` (no database): equality, tenant isolation, no description in the value, occurrence and provider-id distinctness, case
  sensitivity, idempotence, stage behaviour, registration rules. `BlindFingerprintIntegrationTests`: backfill dry run (no key), conversion with
  tombstones, idempotence, per-tenant keys, tenant limit, resume, unique collision, dual-form lookup and tombstones, the guard.
* `PendingSettlementTests` and `ImportBlindFingerprintTests`: dedupe, settlement and stale-hold retirement across clear and blind rows in both directions.
* `FLOWLEDGER_TEST_OWNED_TEXT=1` adds the owned row text group on top of the column flag for the Infrastructure and Api suites; `OwnedTextEncryptionTests` (Postgres): envelopes at rest for split and valuation notes, tracking and no-tracking and `SelectMany` reads, edits, replacement and additions, binding to transaction and tenant, unscoped contexts (owner loaded versus fail closed), flag off identity, backfill (dry run, per tenant, idempotence), verify, decrypt-all (dry run, tamper, idempotence, flag-off read), write-off mode, reencrypt after a DEK rotation, startup guard, tenant export versus whole snapshot; `ShardMoveTests` moves a tenant whose split ids are renumbered and opens the notes on the target.
* `FLOWLEDGER_TEST_BLIND_FINGERPRINT=1` runs the existing Application, Infrastructure and Api suites with the blind fingerprint on (combine with
  `FLOWLEDGER_TEST_COLUMN_ENCRYPTION=1`).
