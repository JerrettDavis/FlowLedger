# ADR 0023 addendum: P1 envelope encryption design calls (#278)

Status: Implemented behind `TenantEncryption:Enabled` (default false, nothing registered while off).
Applies to [ADR 0023 (tenant data protection)](0023-tenant-data-protection.md), phase P1.

## What shipped
* `FlowLedger.SharedKernel/Encryption`: public abstractions (`IKeyProvider`, `ITenantKeyStore`, `ITenantKeyManager`, `IEnvelopeCipher`, `IBlindIndexer`, `IDekUnwrapAuditor`, `EncryptionContext`). SharedKernel so Domain/Application/Infrastructure can all depend on it without a new project; it is not part of the public-API snapshot set.
* `FlowLedger.Infrastructure/Encryption`: internal implementations (`LocalKeyProvider`, `TenantKeyManager`, `EnvelopeCipher`, `BlindIndexer`, `EnvelopeValueConverters`, audit adapter, DI registration). Public API snapshots are unchanged.

## Design calls
1. **Envelope format** `e1:{dekVersion}:base64(nonce|tag|ciphertext)`, AES-256-GCM, random 96-bit nonce. Distinct prefix from `SecretBox` `v1:`/`v2:`, which keeps protecting provider credentials and the raw archive until P4; `SecretBox` helpers (`KeyId`, `ParseKey`) are reused for KEK ids and parsing. The DEK version (not the KEK id) is in the envelope; the KEK id lives on the wrapped DEK record, so rotating the KEK never touches row ciphertext.
2. **AAD** = length-prefixed `(tenantId, table, column, rowId)` (`EncryptionContext.ToAad`). Length prefixes make field boundaries unambiguous. The wrapped DEK is itself bound to `(tenantId, version)`, so a wrapped key row copied to another tenant fails to unwrap.
3. **`IKeyProvider` wraps and unwraps; the KEK never leaves it.** That shape fits KMS/Vault Transit later. It is synchronous because EF value converters are; a remote provider will need to block or pre-warm via the DEK cache.
4. **DEK cache** (default 5 min TTL, `TenantEncryption:DekCacheTtl`) holds raw DEKs in process memory. Audit events (`IDekUnwrapAuditor`) fire on KEK unwraps (cache misses, rewraps), not on creation and not per row. The host adapter queues an `IAuditLog` append (`dek.unwrap`) on the thread pool: best effort, because blocking on I/O is banned in this codebase and decryption must not depend on audit availability. Durable/guaranteed audit is a follow-up.
5. **Blind index** key = HKDF(oldest DEK of the tenant, salt = tenant id, info = `flowledger.blindindex.v1|column`), HMAC-SHA-256 over the NFKC-trimmed upper-cased value, hex output. Deriving from the *oldest* DEK keeps indexes valid across DEK rotation; crypto-shred (destroying all DEKs) destroys them too. Separate keys per tenant and per column. No extra stored key to manage.
6. **Decrypt never creates keys.** Only `Encrypt`/`IndexRoot` create a tenant's first DEK; an unknown tenant or version on decrypt fails.
7. **Uniform failures.** Tamper, wrong tenant/table/column/row and unknown version all surface as `EnvelopeDecryptionException` (a `CryptographicException`).
8. **Rotation.** `Rewrap(tenant)` re-wraps every DEK version still under a non-current KEK (idempotent); `RotateDek(tenant)` adds a new DEK version while old ciphertext stays readable. Lazy row re-encrypt is P6.
9. **No durable key store yet.** `ITenantKeyStore` is implemented by P2's directory store. An in-memory store exists for tests only and is deliberately *not* registered: it would silently lose keys on restart. With the flag on and no store registered, resolving the cipher fails loudly.
10. **EF converters and the row id.** A `ValueConverter` is built per property, not per row, so `EnvelopeValueConverters.ForString` takes a `Func<EncryptionContext>`. P4 must supply a function that resolves tenant plus row id of the entity being read or written (an ambient scope fed by a SaveChanges/materialization interceptor); P1 attaches nothing to the model. `allowLegacyPlaintext` lets reads pass plaintext through while the P4 backfill is in flight (off by default).

## Out of scope for P1 (unchanged)
Persisted key table and migration (P2), RLS (P3), column encryption and backfill (P4), crypto-shred, KEK rotation job and restore-drill update (P6), a KMS/Vault `IKeyProvider`.
