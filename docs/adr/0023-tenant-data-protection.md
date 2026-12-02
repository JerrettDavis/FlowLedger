# ADR 0023 — Tenant data protection: segmentation, per-tenant encryption, decoupled identity

Status: Proposed

## Threat
An attacker exfiltrates the database(s) (backup, SQL injection, stolen role) or finds a code-path tenant-filter bug.
Required: a stolen DB alone reveals little; a bug cannot cross tenants; users cannot be joined to financial data.

## Decision (defence in depth, each layer independent)
1. **Decoupled identity.** The identity store (ADR 0022) is a different database/role from the ledger. The only link is
   `login -> tenant_ref`, a random 128-bit id held in a small "directory" store. The ledger stores no email, name or
   subject. `ledger_tenant_id = HMAC(directory_key, tenant_ref)`, so ledger rows cannot be joined to the directory
   without a key held in KMS/secret store (in neither DB).
2. **Per-tenant envelope encryption.** Each tenant has a random DEK (AES-256-GCM), wrapped by a KEK from a pluggable
   `IKeyProvider` (file/env for self-host; cloud KMS or Vault Transit for prod), stored wrapped in the directory store.
   Sensitive columns (descriptions, notes, merchants, account numbers/names, provider credentials, raw-payload archive,
   see "Query constraints" below) use EF value converters with **AAD = tenant id + table + column + row id**, so a
   ciphertext moved to another tenant or row fails authentication: cross-tenant reads are cryptographically impossible,
   not just filtered. Searchable fields use blind indexes (HMAC with a per-tenant key). Deleting a tenant destroys its
   DEK (crypto-shred), which also covers backups.
3. **Row-level security.** Postgres RLS on every tenant table keyed by `current_setting('app.tenant_id')`, set by a
   connection interceptor per scope; the runtime role has no `BYPASSRLS`; migrations use a separate role. EF query
   filters stay. An architecture test fails the build if a tenant entity lacks filter, RLS policy or encryption mapping.
4. **Sharding.** A `tenant -> shard` map in the directory store routes `FlowLedgerDbContext` to one of N Postgres
   databases (start N=1 with the routing code real). Shards use distinct credentials, so a leaked connection string
   exposes one shard.
5. **Operational.** Backups encrypted with a key separate from the KEK; audit log of DEK unwraps; key rotation job
   (rewrap DEKs, lazy re-encrypt rows); per-tenant export is logged.

## What this does and does not guarantee
* **Stolen DB / backup alone**: ciphertext for sensitive columns, no emails, no join to identities without the HMAC key and KEK. Protected.
* **Row/ciphertext moved between tenants** (SQL injection, bad migration): AEAD with AAD fails. Protected.
* **Bug or forged header in the API process**: encryption alone does *not* help, because the API can unwrap DEKs. Therefore the
  signed tenant assertion (`TenantAssertion`, `TenantNonceCache`) becomes **mandatory** whenever multi-user is on, and DEK
  unwrap requires a verified assertion for that exact tenant; RLS is the second independent barrier.
* **Background jobs** (Worker sync, no user session): the Worker mints its own per-tenant assertions from the fan-out and
  unwraps only for the tenant it is iterating; every unwrap is audit-logged.
* **Fully compromised API host (RCE)**: can reach any tenant it can obtain keys for. Out of scope; mitigated by short DEK cache
  TTL, unwrap audit and anomaly alerts, not eliminated.
* **Query constraints**: numeric amounts, dates and category ids stay plaintext (they feed SQL sums, budgets, forecasts, tax).
  Only free-text identifying fields (description, merchant, notes, account number/name, institution), credentials and the
  raw-payload archive are encrypted. Exact-match lookups use blind indexes; LIKE/search over encrypted text moves in-memory
  per tenant or is dropped. P4 starts with a per-column inventory of how each column is queried.

## Phasing
P0 verify there is no live cross-tenant leak (known: Transfer slice, 735 cross-tenant duplicates) and make assertions mandatory.
Unscoped consumers (`IsUnscoped`, fan-out jobs, `HostWideEntities`, duplicate detection) are enumerated in P3 and RLS policies
are generated from the EF model by a script, not hand-written.
P1 `IKeyProvider` + envelope service + converters + tests (flag off, no behaviour change). P2 identity/directory split.
P3 RLS + interceptor + architecture test. P4 encrypt columns + online resumable backfill. P5 shard router.
P6 rotation + crypto-shred + restore-drill update. Each phase is behind a flag and reversible until P4 backfill completes.

## Non-goals
End-to-end encryption where the server cannot read data (breaks server-side budgeting, tax, AI). Revisit as a premium option.
