# ADR 0023 P5 addendum: the shard router

Status: implemented, **off by default** (`TenantProtection:Sharding=false`). With the flag off there is one ledger database
(`ConnectionStrings:flowledger`), the same shared `NpgsqlDataSource`, the same `AddDbContext` options and no directory lookup: byte for byte
the behaviour of P4. Issue #282. This addendum covers the router, migrations, fan-out and per-shard backups (PR 1). The tenant-move tool and
key rotation / crypto-shred follow in later PRs.

## Configuration

| Setting | Meaning |
|---|---|
| `TenantProtection:Sharding` | master switch (default false). Needs `TenantProtection:Directory=true`: the directory `shards` table is the routing map. |
| `ConnectionStrings:flowledger` | the **primary** shard. Also home of every host-wide table (see below). |
| `ConnectionStrings:flowledger-shard-<name>` | one more shard. `<name>` is 1 to 32 characters of `a-z 0-9 _ -`, starting with a letter, never `primary`. |
| `ConnectionStrings:flowledger-migrator-shard-<name>` | optional separate DDL role for that shard, used only by `--migrate` (like `flowledger-migrator`). |
| `TenantProtection:ShardCacheSeconds` | how long a process caches a tenant's shard (default 30). Bounds how stale a process can be after a tenant move. |

Startup refuses when: sharding is on without the directory; two shards address the same host, port and database; two shards use the same
database user (distinct credentials, so a leaked string exposes one shard); a shard is the directory store; or a name is unsafe. Starting with
zero extra shards is allowed (N=1 with the routing code real).

## Routing rule

`ITenantShardResolver` maps the ledger tenant id a request or job runs as to a shard name: ledger id to `tenant_ref` (the existing
`DirectoryTenantRefResolver`: legacy id, or HMAC derivation), then `directory.shards.shard_name`. It **fails closed**:

* the only input that yields `primary` is "no `shards` row" (or the tenant is not in the directory);
* a directory error propagates (no fallback);
* a row naming a shard this process has no connection string for throws `UnknownShardException`.

The scoped `FlowLedgerDbContext` is built on its tenant's shard (one bounded, named data source per shard, same pool policy as today,
`Database:MaxPoolSize` applies per shard). The context also carries a `ShardRouteGuard` that re-resolves the tenant on every connection open
and refuses when it no longer matches the shard the context was built for (a job scope whose tenant changed after the context was built,
or a tenant moved while a context was alive). An unscoped context goes to `primary`: cross-tenant work must iterate shards.

`HeaderTenantContext` resolves the tenant in its constructor and fails closed, so a request context is never built before the tenant is known.

## Which tables live where

* **Per shard (tenant-owned, every table in `TenantDataCatalog`)**: a tenant's rows live only on its shard.
* **Primary only (host-wide, `HostWideEntities`)**: tenant registry, `app_users` and link codes, audit events, job runs and fire marks, backup
  runs, provider call ledger, webhook replay hashes, system settings, setup wizard state. Every shard has the full schema (one migration
  history) but only primary holds rows of these tables. The tenant list used by background fan-out is `app_users`, i.e. primary.

## Every site that opens a ledger connection

| Site | Disposition |
|---|---|
| Scoped `FlowLedgerDbContext` (`AddDbContext`) | routed per tenant (`ShardRouting.Route`), guard attached |
| `HostDb` and the host-wide stores (user directory, tenant registry, audit, job runs, fire marks, provider calls, setup wizard, backup runs) | primary, by design |
| `DatabaseMigrationService` and `--migrate` | every shard in turn, each under its own advisory lock (`flowledger:migration[:<name>]`), own verified pre-migration snapshot (`Backup:Directory/shard-<name>/`), own destructive-migration guard and RLS policy pass; the first failure stops the run |
| `PostgresReadinessCheck` | ready only when **every** shard is reachable and fully migrated; the message names the lagging shard |
| `LastSyncAgeCheck` | newest sync cursor over all shards |
| `BackupFreshnessCheck` | primary (reads the host-wide `backup_runs`) |
| `BackupRunner` | one verified snapshot, one restore drill and one restic copy per shard, in the same cycle (`ExtraShards`); local pruning per shard root |
| `DataRetention` | prunes every shard |
| `ColumnEncryptionBackfill`, `BlindFingerprintBackfill` (+ verify, decrypt-all) | run on every shard, results summed per column |
| `ProtectionStateGuard` | checks every shard, findings name the shard |
| `SecretReencryptor` (`/api/data/reencrypt-secrets`) | every shard |
| `EfTenantErasure` | erases the target tenant on **its** shard (not the caller's), then the host-wide `tenant_id` tables and the registry row on primary |
| `EfWebhookTenantResolver` | unauthenticated, no tenant: asks every shard |
| `PostgresVersionGuard`, `DataEnvironmentGuard` | every shard / primary, without needing a tenant context |
| Sync cross-process lock, `JobExclusion` | a pure mutex: one fixed database (primary) |
| `DataArchive` (export / import zip) | **refused while sharding is on** (`NotSupportedException`): a single-connection bundle would be silently incomplete. Use per-shard snapshots; the move tool covers tenant portability |
| Worker `TenantFanOut` | unchanged: tenants are listed from primary; each tenant gets its own DI scope whose context is routed to the tenant's shard, so jobs reach every shard |

An architecture test (`ShardRoutingRuleTests`) fails when a source file outside a justified allow-list uses `GetConnectionString("flowledger")`,
`new NpgsqlConnection(`, `OpenUnscopedAsync(`, `new HostDb(`, `UseNpgsql(`, injects `NpgsqlDataSource` or builds a `FlowLedgerDbContext` by hand.

## Operating notes

* Provision each shard's database and role yourself; `--migrate` creates the schema on every configured shard.
* Adding a shard: create the database and role, set `ConnectionStrings:flowledger-shard-<name>`, run `--migrate`, restart. Nothing moves
  until a tenant's `directory.shards` row names the shard (the move tool, a later PR, does that safely).
* Removing a connection string while a tenant still points at it makes that tenant fail closed (`UnknownShardException`), not fall back.
* A shard assignment change takes effect in each process within `TenantProtection:ShardCacheSeconds`. The `ShardRouteGuard` makes a stale
  process fail instead of writing to the old shard.
* Backups: see `docs/self-hosting/backups-and-recovery.md` (per-shard dumps, directory and key escrow).

## Test gates

* `ShardingSettingsTests` (no database): off by default, directory required, name rules, same database, same user, shard equals directory,
  single-database wiring identical to before (single-primary resolver, the shared data source, nothing sharded registered).
* `ShardingIntegrationTests` (two real Postgres servers, Docker-gated): migrations on both shards, tenant A on shard one and B on shard two
  with raw row counts per database and no cross reads, 30 alternating scopes, default to primary, unknown shard fails closed, pinned context
  refuses after a move, fan-out reaches both, readiness names a lagging shard, erasure of another tenant on the other shard, webhook lookup
  across shards, backup cycle snapshots and drills both shards, retention prunes both.
* `ShardRoutingRuleTests` (architecture): the connection-opening allow-list.
