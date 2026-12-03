# ADR 0023 addendum: P4 column encryption and online backfill (issue #281)

Status: implemented behind `TenantProtection:ColumnEncryption` (default false). With the flag off no interceptor is registered, no query is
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

There is no decrypt-all command in this phase. Switching the flag off while envelopes exist would make the application read ciphertext,
so the supported order is: keep the flag on, or restore from a backup taken before the backfill. A decrypt-back command is part of the
follow-up (alongside rotation, P6) and should be built before the first production backfill if a quick reversal is required.

## Test gates

* `ColumnEncryptionModelTests` (no database): catalog resolves against the EF model; every string column of every tenant table is classified in
  the inventory and the inventory's `encrypt` rows equal the catalog; model widths hold a worst-case envelope; the query guard rejects Where,
  Contains, OrderBy, ThenBy, GroupBy, Distinct, projections, Max and `EF.Property` on an encrypted column and allows null checks.
* `ColumnEncryptionIntegrationTests` (Postgres): round trip for every entity kind, flag-off identity, per-row ciphertext, cross-tenant and
  cross-row transplant, tamper, legacy tolerant versus strict, no-op save, unrelated-column save, failed save, forced concurrency conflict,
  export decryption, backfill dry run (no key), backfill, idempotence, resume, per-tenant limit, verify.
* `FLOWLEDGER_TEST_COLUMN_ENCRYPTION=1` runs the existing Infrastructure and Api suites with the flag on (legacy plaintext tolerated).
