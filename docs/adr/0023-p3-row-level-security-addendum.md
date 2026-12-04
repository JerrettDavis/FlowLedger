# ADR 0023 addendum: P3 Postgres row-level security (issue #280)

Status: implemented, off by default (`TenantProtection:RowLevelSecurity=false`). With the flag off nothing is registered, no
connection sends an extra statement and the database is not touched.

## What it is

A second, independent tenant barrier below the EF query filters. Every tenant-owned table gets `ENABLE` + `FORCE ROW LEVEL SECURITY`
and one policy, `flowledger_tenant_isolation`, `FOR ALL`, with the same predicate for `USING` and `WITH CHECK`:

```sql
tenant_id = nullif(current_setting('app.tenant_id', true), '')::uuid
OR current_setting('app.unscoped', true) = 'on'
```

`nullif(..., '')` is deliberate: after a `RESET`, Postgres returns an empty string for a custom setting, and `''::uuid` would raise
instead of matching nothing. No tenant set means `NULL`, so zero rows are visible and no row can be written (fail closed).

## Generator (not hand written)

`RowLevelSecuritySql` (`src/FlowLedger.Infrastructure/Persistence/Rls`) emits the DDL from the EF model through
`TenantDataCatalog.FromModel` (every non-owned root entity with a `TenantId`; the list erasure and export already use). Output is
deterministic, idempotent (`DROP POLICY IF EXISTS` + `CREATE POLICY`) and LF only. The checked-in artifact is
`tenant-rls.generated.sql`; regenerate with

```
FLOWLEDGER_REGENERATE_RLS=1 dotnet test tests/FlowLedger.Infrastructure.Tests --filter RowLevelSecurityArchitectureTests
```

`RowLevelSecuritySql.GenerateRollback` emits the inverse (drop policies, `NO FORCE`, `DISABLE`); it is checked in as `tenant-rls.rollback.generated.sql` next to the forward artifact (same regenerate command, same drift test) so an operator can `psql -f` it; run it before switching the flag off
for good, because a forced policy with no tenant hides every row from a role without `BYPASSRLS`.

When the flag is on, `DatabaseMigrationService` applies the generated SQL after every migrate (including when nothing is pending),
inside the migration advisory lock, so a table added by a new migration is covered in the same run. All former ad-hoc Npgsql tables
are EF entities now, so the model covers them; owned collection tables carry no tenant column and are reachable only through their
owner (cascade), so they have no policy.

## Per-scope tenant (interceptor)

`TenantRlsConnectionInterceptor` runs when EF opens a connection for a `FlowLedgerDbContext` and issues one
`set_config('app.tenant_id', ..., false)` / `set_config('app.unscoped', ..., false)` (session scope, so it holds across the
transactions of that open connection). Pooling safety: Npgsql resets the session (`RESET ALL`) when the connection returns to the
pool as long as `No Reset On Close` is not set (nothing in this repo sets it; **do not set it**), and the interceptor sets both
values on every open. An integration test with `Maximum Pool Size=1` proves the next lease starts with no tenant and no unscoped
flag. A context that is not a `FlowLedgerDbContext`, or whose tenant cannot be read, gets no tenant (fails closed).

## Unscoped bypass consumers (each is explicit and counted)

The unscoped mode is `app.unscoped = on`. It is reachable only by the paths below; each increments the
`flowledger.rls.unscoped_connections` counter (meter `FlowLedger.TenantProtection`, tag `reason`) and context-based ones log at
Information.

| Consumer | Mode under RLS |
| --- | --- |
| `FlowLedgerDbContext.IsUnscoped` (contexts built with `UnscopedTenantContext.Instance`): `--migrate` / `DatabaseMigrationService`, design-time factory, `SnapshotRestoreDrill.MigrateAsync` | interceptor sets `app.unscoped=on` (design-time factory builds its own options: it runs as the migration role) |
| `EfWebhookTenantResolver` (find the tenant from a provider member id) | unscoped context, via the DI options, so unscoped by interceptor |
| `HostWideEntities` (`provider_api_calls`, `backup_runs`, `audit_events`, `job_runs`, `job_fire_marks`, `webhook_replays`, `tenants`, `app_users`, `app_user_link_codes`, `system_settings`) through `HostDb` | no RLS on these tables and `HostDb` options carry no interceptor, so they send nothing and cost nothing. A `HostDb` context that touched a tenant table would see zero rows (fail closed) |
| `TenantFanOut` and the Worker jobs (sync, Home Assistant, asset valuation, outbox dispatcher) | not unscoped: tenant ids come from the host-wide `IUserDirectory`, then each tenant runs in its own DI scope and scoped context, so RLS isolates every iteration |
| Duplicate detection (`DuplicateStore`, merged transactions) | per-tenant scoped context; no bypass needed |
| `EfTenantErasure` (delete another tenant's rows) | scoped to the erased tenant: `set_config('app.tenant_id', <erased>, true)` (transaction local) at the start of the erase transaction |
| `DatabaseSnapshotService`, `SnapshotImport`, `SnapshotRestoreDrill` (data walks), `SecretReencryptor`, `DataRetention` (raw Npgsql, whole database) | `RlsSession.OpenUnscopedAsync(connectionString, reason, ct)`; without it a backup would silently be empty |
| `DataEnvironmentGuard`, `HouseholdTenantBootstrap`, `PostgresVersionGuard`, `ReadinessChecks`, `PostgresAdvisoryLock` | only host-wide tables, catalogs or advisory locks: unaffected |

Limits, stated plainly: the unscoped switch is a session setting the runtime role can set, so RLS defends against application
bugs and a missing query filter, not against arbitrary SQL execution or a fully compromised API host (already out of scope in the ADR).
A stricter variant (a separate pool and role with `BYPASSRLS` for the unscoped consumers) is possible later.

## Runtime role versus migration role

* Migration role: owns the tables, runs DDL and applies the policies. Because `FORCE ROW LEVEL SECURITY` also binds the owner, a
  data-changing migration run outside the app (psql) should use a role with `BYPASSRLS` or set `app.unscoped = on` first. The
  `--migrate` path already runs unscoped.
* Runtime role: `LOGIN NOSUPERUSER NOBYPASSRLS`, no DDL, DML grants only. A superuser or `BYPASSRLS` role skips RLS entirely, so
  RLS only protects when the application connects as this role.
* Configuration: `ConnectionStrings:flowledger` is the runtime connection. Optional `ConnectionStrings:flowledger-migrator` is used
  only by `--migrate` (it replaces `flowledger` for that process). The compose `migrate` service just needs that variable set; the
  compose files and AppHost are intentionally unchanged here.

```sql
CREATE ROLE flowledger_app LOGIN PASSWORD '...' NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
GRANT USAGE ON SCHEMA public TO flowledger_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO flowledger_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO flowledger_app;
ALTER DEFAULT PRIVILEGES FOR ROLE <migration role> IN SCHEMA public
  GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO flowledger_app;
ALTER DEFAULT PRIVILEGES FOR ROLE <migration role> IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO flowledger_app;
```

Rollout: create the roles, deploy with the flag off, switch `flowledger-migrator` and the migrate service, set
`TenantProtection:RowLevelSecurity=true` and run `--migrate` (applies the policies), then point `flowledger` at the runtime role.
Rollback: point `flowledger` back, run the rollback script, set the flag to false.

## Build gates

`RowLevelSecurityArchitectureTests` (no database) fail the build when a tenant-owned entity lacks a query filter, lacks an enabled and
forced RLS policy in the checked-in artifact, when the artifact differs from what the generator emits, or when a host-wide table is
covered. `RowLevelSecurityIntegrationTests` (Testcontainers) prove, connected as a `NOBYPASSRLS` role: no tenant returns zero rows and
cannot write; tenant A cannot read or write tenant B with `IgnoreQueryFilters`; unscoped mode and per-tenant fan-out work; pooled
connections do not leak a tenant; erasure of another tenant still deletes exactly that tenant's rows.
