# ADR 0023 addendum: P2 identity/directory store design calls (#279)

Status: Implemented behind `TenantProtection:Directory` (default false; nothing is registered, no schema is created, ledger behaviour is unchanged).
Applies to [ADR 0023 (tenant data protection)](0023-tenant-data-protection.md), phase P2. Builds on the [P1 addendum](0023-p1-envelope-encryption-addendum.md).

## What shipped
`FlowLedger.Infrastructure/TenantDirectory` (all `internal`; the Infrastructure public-API snapshot is unchanged):
* `DirectoryDbContext`: own schema `directory`, own migration history (`directory.__EFMigrationsHistory`), own migrations folder. Tables: `tenants` (random 128-bit `tenant_ref`, nullable unique `legacy_tenant_id`, status), `logins` (issuer + subject unique, email, display name, `tenant_ref`), `tenant_keys` (wrapped DEKs), `shards` (`tenant_ref` to shard name, default `primary`; routing is #282).
* `DirectoryTenantKeyStore : ITenantKeyStore`, the durable store P1 required. With `TenantEncryption:Enabled` on and the directory off, resolving the cipher still fails loudly (by design).
* `ILedgerTenantIdDeriver` / `HmacLedgerTenantIdDeriver`.
* `DirectoryPopulator` plus the `--directory-populate [--dry-run]` command of the Api host.

## Design calls
1. **Separate store, enforced at startup.** `ConnectionStrings:directory` is required when the flag is on and must not address the same store as `ConnectionStrings:flowledger`: equal text, or the same host + port + database + user, fails host start. A different database or a different role on the same server passes. The directory gets its own `DbContextOptions` (and so its own Npgsql pool), not the ledger's shared data source.
2. **`ledger_tenant_id = HMAC-SHA256(directory_key, tenant_ref)`**, with `tenant_ref` as its 16 big-endian bytes and the first 128 bits of the MAC taken as a Guid. Deterministic, one way. The directory key is 32 random bytes from `TenantProtection:DirectoryKey` (base64) or `TenantProtection:DirectoryKeyFile` (first valid line); it is never stored in the ledger or the directory. Ledger rows then carry no email, subject or `tenant_ref`, and cannot be joined to the directory without that key (the directory holds `tenant_ref` and logins, the ledger holds only derived ids). Rotating the directory key re-keys every ledger tenant id, so it is a re-key migration (later phase), not a config change. The key is read from config rather than `IKeyProvider` because `IKeyProvider` only wraps and unwraps; a KMS-held directory key is a follow-up.
3. **DEKs are keyed by the ledger tenant id**, the id `ITenantKeyStore` callers already use, so P1 code is untouched. They are not stored by `tenant_ref`.
4. **`ITenantKeyStore.Save` cannot overwrite a live key.** It is one atomic upsert that replaces an existing row only when the KEK id differs (a rewrap). Two instances racing to create the same version under the same KEK: the loser throws, so its DEK is never cached or used, and the winner's key stays. A concurrent rewrap race resolves the same way (idempotent; retry).
5. **Population is read-only on the ledger and does not re-key it.** Ledger tenant ids stay as they are; the directory records each in `legacy_tenant_id` so the later re-key can map old to new. `tenant_ref` is random, never derived from the old id.
   * Idempotent: tenants match by `legacy_tenant_id`, logins by issuer + subject, so a re-run adds nothing.
   * Resumable: work commits in batches (default 500, keyset-paged by id); an interrupted run continues where it stopped.
   * `--dry-run` reads both stores, prints what a real run would add and writes nothing, not even the directory schema (a missing schema is read as an empty directory).
   * A login whose home tenant has no `tenants` row gets a directory tenant so the link is not lost (reported as "implied").
   * Real runs migrate the directory schema first. Requires the flag on; otherwise exit code 2.
6. **Directory migrations** are applied by `--migrate`, and by the opt-in/Development auto-migrate path, through `AddDatabaseMigrationService` (no-op while the flag is off). `dotnet ef` now needs `--context` (the two migrate scripts pass `FlowLedgerDbContext`; the directory design-time factory reads `FLOWLEDGER_DIRECTORY_DB`).
7. **Readiness and migration discovery** only count the ledger context's migrations, so the directory migration never shows up as a pending ledger migration.
8. **Layering.** Domain and Application must not reference the directory (architecture tests, by namespace and by name). Only Infrastructure and the Api composition root (`DirectoryPopulateCommand`, via `InternalsVisibleTo`) touch it.

## Operator notes
Dry run first: `dotnet FlowLedger.Api.dll --directory-populate --dry-run` with `TenantProtection:Directory=true`, `ConnectionStrings:directory`, and the directory key set. Prod is a user action; nothing in this change runs it. Back up the directory store and the directory key together with the KEK: losing either makes the ledger unlinkable or undecryptable. The restore-drill update is P6.
