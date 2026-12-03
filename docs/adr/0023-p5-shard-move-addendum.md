# ADR 0023 P5 addendum: moving a tenant between shards

Status: implemented as one operator command. Issue #282 (PR 2 of 3). Needs `TenantProtection:Sharding=true` and the directory; with sharding off it
exits 2. Nothing runs by itself: prod is a user action.

```
dotnet FlowLedger.Api.dll --shard-move <tenantRef> <targetShard> [--dry-run] [--fence-wait-seconds N]
```

`<tenantRef>` is the directory `tenant_ref` (a ledger tenant id is accepted too). Exit codes: 0 done, 1 failure (the tenant stays fenced when the failure
came after the fence: re-run to resume), 2 sharding or directory off, 3 aborted and rolled back (verification mismatch, or a write got through the fence),
4 refused (nothing changed).

## Protocol

1. **Refuse unless it is safe.** Sharding off, unknown tenant, unknown target shard, a fence wait over ten minutes, the two shards on different schema
   versions, and any table that is not classified (tenant-owned, an owned child of one, or in `HostWideEntities`) are refused before anything changes.
   Two Postgres advisory locks are then taken on primary: a per-tenant move lock (no two movers) and the tenant's **sync lock** (`flowledger-sync:<tenant>`,
   the one provider syncs take). A running sync means its writes cannot be fenced, so the move is refused, untouched; retry when it ends.
2. **Fence.** One atomic `UPDATE directory.shards` sets the tenant's `shard_name` to the marker `moving:<source>:<target>`. A colon cannot be part of a shard
   name, so the marker cannot collide with one. The resolver turns the marker into `TenantMovingException` and never caches it, so the fence lifts the moment
   the marker changes. This is a full maintenance fence (reads and writes), not read-only: a read-only mode would still need every writer to cooperate.
3. **Wait out caches.** Other processes may hold the old assignment for up to `TenantProtection:ShardCacheSeconds` (default 30). The tool waits that long plus 2
   seconds (`--fence-wait-seconds` overrides it; a wait over 10 minutes is refused as "fencing impossible"). After that, every process resolves the tenant to the
   marker, so request contexts, `ShardedContexts` (erasure, webhooks, tools) and `TenantFanOut` jobs fail closed (`TenantMovingException`; the fan-out logs it per
   tenant and continues with the others). Connections that were opened before the fence finish their transaction; step 5 detects such a write.
4. **Copy and verify, in one target transaction.** The source is read in a single repeatable-read transaction (counts and hashes describe one instant). The
   tenant's rows (tenant-column tables, plus owned child tables such as `transaction_splits` reached through their parent) are COPY-ed as CSV text into a temp
   staging table on the target and inserted from it, parents first (COPY into an RLS table is refused by Postgres, an INSERT is not). Any earlier partial copy on
   the target is deleted first inside the same transaction. Connections use the explicit RLS-unscoped mode, so it works with row-level security on and a plain
   runtime role. Per table, the target's row count and an order-independent hash of every row's text form must equal the source's snapshot, and so must the stored
   ciphertext of every encrypted column of the tenant.
   * **Ciphertext moves verbatim.** An envelope's AAD is tenant id, table, column and row id, none of which change, so the same bytes still decrypt on the target.
     The verification compares the encrypted values themselves; the test also decrypts them through the application on the target.
   * **Blind fingerprints and unique indexes** are copied as stored (the fingerprint is a keyed hash of the tenant, not of the shard) and enforced by the same unique
     indexes on the target.
   * **Serial keys are renumbered.** `transaction_splits.id` is a serial shared by every tenant of a shard; copying it verbatim would collide with other tenants'
     rows on the target. A serial or identity column gets a fresh value from the target's own sequence (in the source's order) and is left out of the hash. Nothing
     references those ids; a table whose serial key is referenced by another table is refused.
5. **Re-check the source.** Its counts and hashes must still equal the snapshot. A difference means a write got through the fence: roll the target back, lift the
   fence, report (exit 3), lose nothing, retry with a longer fence wait.
6. **Commit, flip, purge.** Commit the target, flip the directory pointer with one atomic `UPDATE ... WHERE shard_name = <marker>` (which lifts the fence),
   invalidate this process's cache, delete the tenant from the source children first, and prove the source holds no rows of the tenant. The source is never
   touched before the target is verified, committed and current.

The directory pointer, the audit trail (`shard.move.fenced`, `.flipped`, `.complete`, `.aborted`, `.purged-strays`; no tenant id column value, so erasure keeps
them) and the two locks are the only state outside the ledger shards.

## Resuming and rolling back

* The marker is the durable state. After a crash before the flip the tenant stays fenced; run the same command again (the target must be the one in the marker,
  anything else is refused). The leftover target copy is discarded and redone in one transaction, so nothing is doubled.
* After a crash between the flip and the purge the tenant is already served from the target and the source holds stray rows. Run the command again with the same
  target: each stray copy is compared (counts and hashes) with the target and purged only if identical; if the tenant has written on the target since, they differ and
  the tool refuses to delete either.
* A verification mismatch or a write through the fence rolls itself back (target emptied, marker restored to the source). There is no manual rollback step.
* Moving back is just another move.

## Limits and caveats

* One target transaction means a very large tenant holds it open for the whole copy; there is no incremental, restartable-from-row-N mode. A failed copy is redone.
* The fence is per tenant and honours cache TTLs; it cannot stop a connection that is already open and mid-write (step 5 catches it). Keep jobs from starting
  by leaving the tenant's sync lock to the tool, as above.
* Primary-only host rows (login directory, registry, audit) never move; only the shard-resident tenant data does. Moving the household tenant is allowed.
* A restore of an old shard backup after a move would resurrect rows the directory no longer points at: restore the directory and every shard from the same cycle.

## Test gates

`ShardMoveTests` (two real Postgres servers, column encryption and RLS on): full move (rows, pointer, purge, ciphertext byte-identical and decryptable, bystander
untouched, the moved tenant keeps working through the request path on the target), dry run, a plain non-superuser runtime role under row-level security, fail
closed while fenced (resolver, request path, explicit contexts), a write through the fence aborts and loses nothing, verification mismatch rolls back, interrupt
after the fence and after the committed copy then resume (not doubled), crash after the flip then verified purge, stale strays never deleted, running sync or second
mover refuses untouched, refusals, round trip, serial child keys renumbered without collisions.
