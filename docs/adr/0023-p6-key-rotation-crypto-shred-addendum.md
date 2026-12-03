# ADR 0023 P6 addendum: key rotation, crypto-shred and the directory backup

Status: implemented as three one-shot operator commands (nothing runs by itself; prod is a user action) plus the directory database joining
the scheduled backup. Issue #282. The commands need `TenantEncryption:Enabled=true` (with the KEK) and `TenantProtection:Directory=true`;
otherwise they exit 2 ("not enabled"). Column encryption and sharding may each be on or off.

## Key hierarchy (what lives where)

* **KEK** (`TenantEncryption:Kek`, `KekPrevious`, `KekFile`): outside both databases, by design. Unwraps DEKs.
* **DEK**, one per tenant and version: stored wrapped in `directory.tenant_keys` (directory database). Encrypts the catalog columns.
* **Blind-index root** (blind fingerprints and blind lookups): the tenant's **oldest** DEK. It is not a separate stored key, so it survives
  DEK rotation and is destroyed exactly when the DEKs are.
* **Directory key** (`TenantProtection:DirectoryKey`): derives the pseudonymous ledger tenant ids. Not touched by any of these commands.

## `--key-rotate-kek [--dry-run]`

Set the new KEK as `TenantEncryption:Kek` and the old one in `TenantEncryption:KekPrevious`, then run it. Every wrapped DEK whose KEK id is not the
current one is unwrapped (previous KEKs still unwrap) and re-wrapped under the current KEK, per tenant, in the directory store. Ciphertext in the
ledger is not touched. `--dry-run` counts only. Exit 3 while any DEK is still on another KEK or one could not be unwrapped (a missing
`KekPrevious`): the old KEK must be kept until it reports 0 remaining. Idempotent, safe to re-run, safe next to the running app (a wrap is replaced
only when its KEK id changes). Audited as `key.kek-rotate`.

## `--key-rotate-dek <tenant> [--resume] [--dry-run] [--batch N]`

`<tenant>` is the ledger tenant id or the directory `tenant_ref`. Creates DEK version n+1 (new writes use it; old versions stay readable), then
re-encrypts every encrypted column of that tenant on every shard under the new version: online, keyset-paged by id, one compare-and-swap UPDATE per
row on the old envelope (a row edited meanwhile is skipped and picked up by the next pass), idempotent (a row already on the target version is never
selected), resumable, one audit event per batch (`column-encryption.reencrypt`). Each value is opened and re-sealed in memory: plaintext is never
written to the database in between. An envelope that does not authenticate is left in place and reported, never overwritten. Exit 3 while envelopes
remain on an older version.

A running API or Worker keeps its cached DEK for up to `TenantEncryption:DekCacheTtl` (default 5 minutes) and keeps writing under the previous
version until then. Run `--resume` after that window to sweep the stragglers (it does not create another version). Old versions are never deleted by
this command; retire them only by crypto-shred of the tenant.

* Column encryption **off**: nothing is encrypted, so the rotation just creates a version and finds no envelopes.
* Blind fingerprints are unaffected (the index root is the oldest DEK).

## `--tenant-crypto-shred <tenant> [--confirm <token>]`

Irreversible. Without `--confirm` it changes nothing and prints the token (`shred-` plus 12 hex characters of the tenant id, so a token cannot be
pasted from another tenant's command) and any warnings; exit 4. With the matching token:

1. refuses the household tenant and the empty id (same rule as tenant offboarding) before touching anything;
2. audit `tenant.crypto-shred.begin`;
3. destroys every DEK version of the tenant in the directory store (this destroys the blind-index root too) and drops this process's cached copies;
4. audit `tenant.crypto-shred.keys-destroyed`;
5. erases the tenant's rows through `ITenantErasure` on the **tenant's own shard** (plus the primary-side host rows and registry mark, P5);
6. audit `tenant.crypto-shred.complete`.

The audit rows carry no tenant id (the tenant is named in the target text by its pseudonymous ledger id), because tenant erasure removes a tenant's
audit rows and the record of a shred has to outlive it. Re-running after a failed erase finds no keys left and finishes the erase.

What it guarantees, and what it does not:

* **Column encryption on:** any ciphertext of the tenant that survives anywhere (snapshots, restic copies, a leaked dump, a restored shard) can no
  longer be opened: there is no key, no way to derive one, and decrypting never creates one. The test captures a ciphertext before the shred and
  proves `Decrypt` throws afterwards without minting a new key.
* **Column encryption off:** rows and backups hold plaintext, so destroying keys makes nothing unreadable. The live rows are still erased, but
  backups remain readable. The command prints this warning.
* **Blind fingerprints on:** the HMAC key is gone, so fingerprints in backups can never be recomputed or matched: a restored copy of the tenant
  is permanently **unjoinable** (a re-import of the same file would not dedupe against it). That is the point, and it is why the warning is shown.
* **Other running processes** may hold the tenant's DEKs in memory for up to `DekCacheTtl`; restart them to make the cut immediate. Offboard or
  suspend the tenant first, so nothing writes while the shred runs (a write after the shred would create a fresh DEK for an empty tenant).
* Directory rows of the tenant (login, shard assignment, billing) are not touched here; they carry no ledger data.

## The directory database in the scheduled backup

When `TenantProtection:Directory` is on, every backup cycle also snapshots the directory database (all tables of the `directory` schema:
logins, `tenants`, the tenant to shard map, billing state and the wrapped DEKs in `tenant_keys`) to `{Backup:Directory}/directory/backup-*`,
verified with the same manifest, hashes and row counts as a ledger shard, restored into a scratch database migrated with the directory's own
migrations (`SnapshotRestoreDrill.RunDirectoryAsync`), counted against the manifest and the live tables, and dropped. It is copied off site by
restic with the shards and pruned with the same retention. A failed directory snapshot or drill fails the run and appears in the drill problems
as `[directory] ...`. The drill role needs `CREATEDB` (and, like the ledger drill, the right to `SET session_replication_role`) on the directory
server; without them the drill reports a failure rather than passing silently.

**The KEK is in neither database**, so a directory backup alone cannot open anything. Escrow the KEK (and the directory key) separately; losing
the KEK loses every encrypted row in every backup. See `docs/self-hosting/backups-and-recovery.md`.

## Test gates

* `KekRotationIntegrationTests` (two Postgres servers): dry run writes nothing; rotation rewraps every tenant's keys on both shards' tenants;
  idempotent; ciphertext unchanged; a host holding only the new KEK reads everything; a key that cannot be unwrapped is reported and left alone.
* `DekRotationAndShredIntegrationTests`: DEK rotation re-encrypts only that tenant on its own shard (raw `e1:2:` versus `e1:1:`), keeps old versions,
  everything readable, idempotent and resumable, an unauthenticated envelope is left and reported; crypto-shred token handling, keys gone, rows erased
  on shard two, captured ciphertext undecryptable and no key re-minted, other tenant untouched, audit survives, re-run is a no-op; household refused;
  the scheduled backup writes and verifies a directory snapshot (with `tenant_keys` and `shards`), its drill passes, a tampered snapshot fails the drill.
* `CryptoShredFlagTests` (no database): no token means no change; flag-off and blind-fingerprint warnings; the token is tenant-bound.
