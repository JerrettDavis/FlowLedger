# ADR 0023 P7 addendum: re-keying the ledger tenant id to its HMAC id

Status: implemented as one operator command, **flag-off** (`TenantProtection:LedgerRekey=false`). Issue #315 (parent #273). Nothing runs by itself and the
production database was never touched: the protocol was proven on a throwaway copy of a verified backup (see "Evidence"). Needs the directory
(`TenantProtection:Directory=true`); column encryption and sharding may each be on or off.

```
dotnet FlowLedger.Api.dll --tenant-rekey <tenant_ref> [--rollback] [--dry-run] [--offline] [--allow-unreadable-secrets]
                          [--artifact-dir D] [--snapshot-dir D] [--fence-wait-seconds N]
```

`<tenant_ref>` is the directory `tenant_ref` (a legacy ledger id is accepted for a tenant that was not re-keyed yet). Exit codes: 0 done, 1 failure (the tenant
stays fenced when the failure came after the fence: re-run), 2 directory or flag off, 3 aborted and rolled back (verification mismatch), 4 refused (nothing changed).

## What "the ledger id" is bound into

After `--directory-populate` the ledger still carries the legacy random tenant id (`directory.tenants.legacy_tenant_id`). Re-keying means the id becomes
`HMAC-SHA256(directory_key, tenant_ref)` (P2). That id is not only a column value, so it moves in one protocol:

| Bound into | How it is carried over |
|---|---|
| `tenant_id` of every tenant table (and owned children through their parent), RLS policies | `UPDATE ... SET tenant_id` in one shard transaction. Policies compare to the session setting, so they need no change. |
| AAD of every column envelope (`e1:`: tenant, table, column, row id) | Every envelope is opened under the old context and sealed under the new one in the same transaction. |
| AAD of SecretBox v2 values (Home Assistant webhook, integration credentials) | Same: open under the old binding, seal under the new. |
| DEK wrap (`flowledger.dek.v1|tenant|version`) and the `directory.tenant_keys` key | Every DEK version is copied to the new id, re-wrapped (same bytes, same version numbers). The old rows are kept: they are what a rollback copies back. |
| Blind fingerprint (`b1:`, HKDF salt = tenant id; one way, cannot be recomputed) | The salt **follows the tenant**: `directory.tenants.ledger_index_salt` records the id the hashes were made with, and `LedgerIdentityCache.SaltFor` returns it. A tenant that was never re-keyed has no salt and hashes byte for byte as before (a test pins it). |
| Host registry and logins: `tenants.id`, `app_users.tenant_id`, link codes, audit rows | One primary transaction. |
| Pending outbox events (the payload names the tenant) | `replace` in the payload, in the shard transaction. |
| Shard map and Stripe customer mapping | Keyed by `tenant_ref`, which never changes: nothing to do. |

Not moved: **raw archive objects** (`raw/{provider}/{tenant:N}/...`). Their storage keys are referenced from other rows and their AAD is read from the key path,
so they stay readable under the old id. To keep erasure complete (#347), `EfTenantErasure` also erases the tenant's retired id (`legacy_tenant_id` of a `rekeyed` tenant whose derived id is being erased) through `ITenantFileEraser`; the AAD is not re-sealed. Keep `legacy_tenant_id` in the directory for as long as the archive exists.

## Which id is current (one rule)

`LedgerIdentity.Current(record)`: state `rekeyed` gives the derived id; otherwise `legacy_tenant_id`, or the derived id for a tenant that never had one. The
other id is **retired** and must never resolve or be written under: `DirectoryTenantRefResolver` (which used to try the legacy id first), `ShardMover`
and `KeyLifecycle` all use the rule, and found mappings are cached for 30 seconds instead of forever. A request that still carries a retired id (a stale
session or signed header) is refused with the same 401 as a missing tenant header by `RetiredTenantMiddleware`, so it can neither read an empty tenant nor
write orphan rows. While an operation is in flight both ids are refused.

State lives in `directory.tenants.ledger_rekey_state`: null, `forward`, `back` (in flight, resumable) or `rekeyed`. New columns: `ledger_rekey_state`,
`ledger_index_salt`, `ledger_rekeyed_utc` (one directory migration, nullable, additive).

## Protocol

1. **Refuse unless safe.** The household tenant (its id is pinned in `Tenancy:LegacyTenantId` and used by background jobs), a tenant with one id only,
   an operation of the other direction in flight, rows under both ids, a table that is not classified, a provider sync running (its advisory lock is taken),
   stored secrets that do not open with the configured key (a wrong or missing `Secrets:EncryptionKey` looks exactly like that; `--allow-unreadable-secrets`
   overrides), encrypted values without the KEK. **Sharding off needs `--offline`**: with no shard directory there is nothing that holds requests off the
   tenant, so the operator asserts the api and worker are stopped.
2. **Snapshot.** Before the first change a verified snapshot (`DatabaseSnapshotService`, the scheduled backup's own code, manifest and hashes re-read) of
   the tenant's shard, the host database and the directory. The run does not start if one fails to verify. `--snapshot-dir` (default: the backup root).
3. **Fence.** One directory transaction records the in-flight state and, with sharding on, flips the shard row to `rekey:<shard>`; the resolver turns it into
   `TenantMovingException` like a move. The tool then waits `max(ShardCacheSeconds, 30) + 2` seconds (`--fence-wait-seconds` overrides, at most ten minutes).
4. **Keys.** Copy the DEK versions to the new id.
5. **Shard**, one transaction (RLS-unscoped, constraints deferred): re-seal envelopes and secrets, rewrite `tenant_id`, then verify before commit: nothing left
   under the old id; per table the row count and an order-independent hash of every column except `tenant_id` and the re-sealed ones; a plaintext digest per
   re-sealed column computed before and re-computed after by opening each value under the **new** context. A mismatch rolls the transaction back, lifts the fence and
   exits 3.
6. **Host rows** on primary, one transaction, idempotent.
7. **Flip.** The state becomes `rekeyed` (null after a rollback), the blind fingerprint salt is recorded, the shard row is restored, caches are invalidated.

Every step is idempotent and the state is the durable resume marker: after a crash run the same command again (the other direction is refused while one is in
flight). The audit events (`tenant.rekey.fenced`, `.complete`, `.aborted`) carry **one** id, never an old/new pair, and no tenant id column value.

## Rollback

`--tenant-rekey <tenant_ref> --rollback` is the same engine in the other direction (legacy id read from `directory.tenants.legacy_tenant_id`, derived id recomputed from
the ref and the key): re-seal back, `tenant_id` back, host rows back, state cleared. It needs the retained old DEK rows and `legacy_tenant_id`, so **do not
clear either** until you have decided the re-key is permanent (that decision, and when to drop the legacy ids, is the operator's: this change never does it). The
**rollback artifact** (`--artifact-dir`, default `./rekey-artifacts`, outside both databases) holds the `tenant_ref`, phase log and per-phase digests only: no
ledger id, so it can sit next to backups. The verified snapshots are the second line of rollback.

## Limits and caveats

* One transaction per shard, so a very large tenant holds it for the whole rewrite (the local drill re-keyed 3,943 ledger rows and 2,949 sealed values in a few seconds). A failed run is redone.
* New sign-ups still get random ids from `EfUserDirectory`; making provisioning derive the id is a separate change, so decoupling is complete only for tenants that were re-keyed.
* Historical audit text still contains old ids (`tenant=<old>` in earlier events). Re-key audit events name one id only.
* Raw archive objects: see above.
* A restore of an old backup after a re-key resurrects the old ids with a directory that says `rekeyed`: restore the directory and every shard from the same cycle (the same rule as shard moves).
* The household tenant keeps its id by design. On an instance whose only tenant is the household nothing is eligible; the command is for the tenants open sign-up creates.

## Evidence

* `TenantRekeyTests` (two real Postgres servers, column encryption and RLS on): dry run changes nothing; full re-key (rows, envelopes re-sealed and opening through the app, Home Assistant secret under its new binding, keys copied, host rows, blind fingerprint equal before and after, old id blocked and unresolvable, bystander untouched, artifact and audit carry no pair); rollback and forward again; never-re-keyed tenants hash byte for byte as before; interrupted after the shard commit then resumed to the same end state; verification mismatch rolls back and unfences; refusals (household, nothing to roll back, sharding off without `--offline`, unknown tenant); the snapshots are taken and verify.
* `RetiredTenantMiddlewareTests`: a request still carrying a retired id is refused, current and unknown ids pass, directory off does nothing.
* `RestoredBackupRekeyDrillTests` (opt-in, `FLOWLEDGER_REKEY_DRILL_BACKUP=<backup folder>`): restores a real backup into a throwaway container, populates the directory, turns on encryption and blind fingerprints with throwaway keys and backfills, re-keys, proves the application reads the identical data under the new id, rolls back and proves every table has the rows it had.
