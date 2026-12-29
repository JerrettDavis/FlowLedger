# Key management: KEK and directory-key escrow, rotation, and the DEK cache

This is the operator runbook for the three secrets that decide whether encrypted tenant data can ever be read again. It covers what each key is, how to
escrow it, how to rotate it, how to recover when one is lost, and how long a running process keeps using a key after you rotate or destroy it. It
assumes the protection flags are already on; the order to turn them on is in [the open sign-up rollout](open-signup-rollout.md), and the backup side is
in [backups and recovery](backups-and-recovery.md). Design: [ADR 0023](../adr/0023-tenant-data-protection.md), [P1](../adr/0023-p1-envelope-encryption-addendum.md),
[P2](../adr/0023-p2-directory-store-addendum.md), [P6](../adr/0023-p6-key-rotation-crypto-shred-addendum.md). Tracking issue: #314.

Everything here is **operator-only**. Nothing in the repository rotates, escrows or restores a key for you, and nothing runs by itself.

## What the keys are

| Key | Config | Held where | What it does | If every copy is lost |
| --- | --- | --- | --- | --- |
| **KEK** (key-encryption key) | `TenantEncryption:Kek`, `:KekPrevious`, `:KekFile` | Outside both databases, by design. Process memory at runtime. | Wraps and unwraps every tenant DEK (AES-256-GCM, additional data binds the wrap to tenant and version). | **Every encrypted row, in every backup, for every tenant is unreadable. No recovery, no back door.** |
| **DEK** (data key), one per tenant and version | none (generated) | Wrapped, in `directory.tenant_keys` in the **directory database**. | Encrypts the catalog columns and is the root of blind fingerprints (the oldest version). | Same as losing the KEK for that tenant; this is also what crypto-shred destroys on purpose. |
| **Directory key** | `TenantProtection:DirectoryKey` or `:DirectoryKeyFile` | Outside both databases, by design. | `ledger_tenant_id = HMAC-SHA256(directory_key, tenant_ref)` truncated to 128 bits. | Ledger ids can no longer be linked to logins, `tenant_ref` or billing, and every DEK lookup (DEKs are keyed by the ledger id) fails. Treat as total loss. |

Both the KEK and the directory key are 32 random bytes, base64. `LocalKeyProvider` is the only key provider shipped: it reads the KEK from settings or a
file and holds it in memory. The provider is pluggable (see [Extending the key provider](#writing-a-key-provider)); a KMS or Vault provider is **not implemented** here.

How the settings are read, because the details matter when you rotate:

* `TenantEncryption:Kek` is strict: a value that is not 32 bytes of base64 stops the host. `TenantEncryption:KekPrevious` is **lenient**: a comma or
  semicolon separated list where an entry that does not parse is silently dropped. A typo in `KekPrevious` therefore shows up later as DEKs that cannot be
  unwrapped (`--key-rotate-kek` exits 3), not as a startup error.
* `TenantEncryption:KekFile` holds one base64 key per line. If `Kek` is unset, the **first valid line is the current KEK** and the remaining lines are
  previous KEKs. If `Kek` is set, every line of the file is a previous KEK.
* `TenantProtection:DirectoryKeyFile` uses the **first valid line only**. The key must be at least 32 bytes.
* A KEK is identified by a key id (first 4 bytes of its SHA-256, hex). Each wrapped DEK records the id of the KEK that wrapped it, so a provider can pick
  the right previous KEK. The id is not secret and appears in `dek.unwrap` audit events and in `directory.tenant_keys`.

Prefer the `*File` keys with mounted secrets over environment values.

## Escrow

Do this **before** the first DEK exists (rollout Stage 0, then again after every rotation).

1. Generate each key once: `openssl rand -base64 32`.
2. Keep **at least two independent copies of the KEK and of the directory key**, in places that survive the loss of the host **and** of the backup
   repository: for example a password manager vault, plus a sealed offline copy (printed or on an encrypted USB stored elsewhere). A copy next to the
   backups, or in the database the key protects, is not escrow.
3. Record each key's id alongside the copy (the KEK id is the first 4 bytes of the SHA-256 in hex; `directory.tenant_keys.kek_id` shows which ids are in use),
   so you can tell which copy is current without exposing the key.
4. **Read one copy back** and prove it is the key in use: compare its id with the id in `tenant_keys`, or start a scratch host from it and decrypt something.
5. Escrow the directory key with the KEK as a pair, and keep both in step with the directory database backup. A directory backup restored without the
   directory key cannot be joined to the ledger; a ledger backup restored without the KEK is ciphertext.
6. Re-check escrow whenever you rotate, and at least once a year by restoring from it (see [Rehearse a recovery](#rehearse-a-recovery)).

Two commands own the KEK part of this (issue #338, both idempotent, neither prints key material):

```bash
dotnet FlowLedger.Api.dll --kek-escrow generate --escrow-file /secure/kek.txt   # creates the file once; re-running only reports its key id
dotnet FlowLedger.Api.dll --kek-escrow verify   --escrow-file /fetched/copy.txt # the read-back
```

`verify` exits `0` only when the copy is the KEK this host runs with and, with the directory store on, a provider built from that copy alone unwraps every wrapped data key. Exit `3` means not proven (different key, data keys still on a previous KEK, or an unwrap failure); exit `2` means no KEK or no usable file. Run it against the copy you fetched from escrow, not the file on the host. The wizard enforces the same idea for the KEK and the directory key: *Confirm backup* needs the key pasted back from the escrow copy and its fingerprint must match, so a tick-box alone is not accepted.

The setup wizard's *Encryption and directory keys* step can generate keys once and asks you to confirm the backup. Treat that confirmation as a
reminder, not as proof: only a read-back is proof.

## Rotate the KEK (online, reversible)

When: routine hygiene (for example yearly), a person with access to the key leaves, or the key may have been exposed. Rotating the KEK re-wraps the DEKs
only; **no ledger ciphertext changes and nothing is re-encrypted**, so it is quick and safe next to the running app.

1. Take a verified snapshot first (the nightly backup, or run one by hand) and make sure the directory snapshot is included.
2. Generate the new KEK and escrow it (two copies) **before** using it.
3. On **every host that opens the ledger** (api, worker and the one-shot command), set `TenantEncryption:Kek` to the new key and
   `TenantEncryption:KekPrevious` to the old one (comma separated if more than one). Or, with a key file, put the new key on the first line and the old
   ones below it with `Kek` unset. Restart the api and worker so they pick up the pair. This alone is safe: the new KEK wraps new DEKs and the
   previous KEK still unwraps the old ones.
4. Dry run, then the real run, from the api image with the same environment as the api:

   ```bash
   dotnet FlowLedger.Api.dll --key-rotate-kek --dry-run   # counts only
   dotnet FlowLedger.Api.dll --key-rotate-kek
   ```

   Exit `0` means every DEK is now wrapped by the current KEK. Exit `3` means a DEK is still on another KEK or could not be unwrapped, which almost always
   means a previous KEK is missing from `KekPrevious`. Fix the setting and run again (the command is idempotent). Exit `2` means the flags are not on.
5. **Keep the old KEK until the command reports 0 remaining.** Then keep it escrowed as well for as long as you keep any backup taken before the
   rotation (a restore of an older directory snapshot needs the KEK that wrapped its DEKs; see the next section).
6. Remove the old key from `KekPrevious` only after the verify step below, then restart.

Verify: the run reports 0 remaining, `dek.unwrap` events in the audit log now carry the new KEK id, and a host started with only the new KEK reads
everything (the integration tests prove this against two Postgres servers).

Rollback: rotate back with the two settings swapped. The wrap is replaced only when its KEK id changes, so repeating is harmless.

### Restoring an older directory backup after a KEK rotation

A directory snapshot taken before a rotation holds DEKs wrapped by the **old** KEK. To restore it you need the old KEK as `KekPrevious`, then run
`--key-rotate-kek` again to move them to the current KEK. This is why retired KEKs stay in escrow for as long as the oldest backup you might restore.

## The directory key does not rotate

There is no command that rotates `TenantProtection:DirectoryKey`, and **you must not change it** after the directory is populated. Changing it re-derives every
ledger tenant id, so every row's `tenant_id`, every DEK lookup and every encryption context (the additional data of every encrypted value contains the
tenant id) would stop matching. A re-key is a **migration**, not a config change: it would rewrite the ledger ids on every shard and decrypt and
re-encrypt the catalog columns in the same transaction as the id rewrite ([P4 addendum](../adr/0023-p4-column-encryption-addendum.md), AAD constraints).
The directory records each tenant's `legacy_tenant_id` so that mapping is possible. `--tenant-rekey` ([P7 addendum](../adr/0023-p7-ledger-rekey-addendum.md), flag-off) moves a tenant from its legacy id to the id derived with the **current** key and back; it does not rotate the directory key itself (derived to derived), which is still not supported. Until it is:

* Protect the directory key as strongly as the KEK, and escrow it the same way.
* If it is exposed (not lost), the attacker still needs the directory database to link anything, and the KEK to read anything. Tighten access to the
  directory database and plan the re-key migration as a deliberate project with a verified snapshot, not an emergency edit.
* If it is lost, restore it from escrow. There is nothing to regenerate: a new key yields different ids and orphans every tenant.

## Rotate one tenant's DEK, and crypto-shred

These are the per-tenant operations from the [P6 addendum](../adr/0023-p6-key-rotation-crypto-shred-addendum.md): `--key-rotate-dek <tenant>` creates version
n+1 and re-encrypts that tenant online on every shard; `--tenant-crypto-shred <tenant> [--confirm <token>]` irreversibly destroys the tenant's DEKs and
erases its rows. Their exit codes and guarantees are in that addendum and in the rollout runbook; this section only covers how long other processes keep
the old key.

### How long a running process keeps a DEK (the cache)

`TenantKeyManager` keeps unwrapped DEKs in process memory for `TenantEncryption:DekCacheTtl` (default `00:05:00`; must be positive) so that a list of rows
does not unwrap a key, or query the directory, per value. A cache hit does not touch the key provider, so the `dek.unwrap` audit is roughly one event per
tenant and version per TTL window, not per row.

| Situation | In the process that ran the command | In every other running process (api, worker) |
| --- | --- | --- |
| **DEK rotation** | New writes use the new version at once (the cached "newest version" is dropped). Old versions stay readable. | Keep sealing under the **previous version for up to `DekCacheTtl`**, then pick up the new one. Nothing is lost: the old version is still valid. Run `--key-rotate-dek <tenant> --resume` after the window to re-encrypt the stragglers written meanwhile. |
| **Crypto-shred** | Cached DEKs are dropped at once; decrypting fails immediately and never mints a key. | May still **decrypt that tenant's data and may still write** with the destroyed DEK for **up to `DekCacheTtl`**. Restart them to make the cut immediate. |
| **KEK rotation** | Not applicable (ciphertext and DEKs do not change). | Not applicable. A process that has not yet been given the new KEK pair keeps working only while the previous KEK it holds still unwraps. |

Review notes (issue #314), so the behaviour is explicit rather than inferred:

* The one-shot command and the running api are different processes, so an in-process invalidation cannot reach the running one. There is no cross-process
  signal; the TTL **is** the bound. The behaviour is pinned by `DekCacheStalenessTests` (the operating process is cut off at once; another process is
  stale for no longer than the TTL, in both directions).
* Writes after a shred are the real hazard, not reads: a process whose cache has lapsed after the shred would create a **fresh DEK** for the now-empty
  tenant. That is why the runbook says to offboard or suspend the tenant first, so nothing writes while the shred runs.
* Shortening `DekCacheTtl` shortens the stale window and raises directory round trips and `dek.unwrap` volume. Lengthening it does the opposite. The
  default is a sensible middle; a setting under a minute is rarely worth it, because restarting the processes is the zero-wait option.
* To make a rotation or shred take effect everywhere at once, restart the api and worker after the command. A restart empties every cache.
* A DEK fetch that races a shred inside the same process can in theory re-cache a key that was read just before it was destroyed; the entry still
  expires at the TTL. It is a bounded edge, not a gap in the guarantee, and it is covered by the same "offboard first" rule.

### The audit of DEK unwraps is best effort

Each unwrap is appended to the host audit log as `dek.unwrap` (actor `system`, tenant, `dek:v<version>;kek:<kekId>`) on a background task, because the
encryption hook is synchronous and must not block on I/O. If an append fails, or the process stops before it runs, **the event is lost and decryption still
succeeds**. Do not treat the absence of a `dek.unwrap` row as proof that no unwrap happened. Guaranteed delivery needs a durable outbox, which does not
exist yet (see below). The durable, authoritative audit events are the operator ones: `key.kek-rotate`, `key.dek-rotate`, `column-encryption.reencrypt`
and the `tenant.crypto-shred.*` rows.

## Recovery: when a key is lost

| Lost | State | What to do |
| --- | --- | --- |
| One copy of the KEK or directory key; another copy is intact | Healthy | Replace the lost copy from the intact one today. Do not wait. |
| The KEK, **all** copies | Unrecoverable | Encrypted rows and every backup of them are permanently unreadable. Restore from escrow if any copy exists anywhere (an old host's secret store, a previous container's mounted secret). If none exists, the data is gone; start a new ledger. |
| A **previous** KEK, but the current one is intact | Partial | DEKs still wrapped by the lost KEK cannot be unwrapped (`--key-rotate-kek` exits 3 and names them). Those tenants' encrypted data is unreadable unless you can restore a directory snapshot in which those DEKs are wrapped by a KEK you still have. |
| The directory key, all copies | Unrecoverable | See [The directory key does not rotate](#the-directory-key-does-not-rotate). |
| The directory database, keys intact | Recoverable from backup | Restore the latest verified directory snapshot, then the shards from the same backup cycle ([backups](backups-and-recovery.md)). DEKs created after that snapshot are gone, and so is anything encrypted under them, which is another reason to back up the directory every cycle. |

## Rehearse a recovery

Do this once before you take real signups, and again after any rotation. Use scratch infrastructure only:

1. Start a scratch Postgres and a scratch host. Restore the latest directory snapshot and ledger snapshot into it ([the restore drill](backups-and-recovery.md)
   is the reference procedure).
2. Configure the scratch host from the **escrowed copies** (not from production's environment): `TenantEncryption:Kek`, any `KekPrevious`, and the
   directory key.
3. Sign in as a test tenant, or read a few encrypted rows through the API, and confirm they decrypt. Run `--key-rotate-kek --dry-run`: it must report 0
   DEKs that cannot be unwrapped.
4. Write the date and the key ids you tested into your own operations log.

## Writing a key provider

The KEK boundary is one small interface, `IKeyProvider` (`FlowLedger.SharedKernel.Encryption`). FlowLedger ships **only** the file/env provider (`local`,
the default) and deliberately has **no cloud dependency**: a KMS or Vault Transit provider is code you add, not something to enable. The extension points are:

| Extension point | Where | What you provide |
| --- | --- | --- |
| `IKeyProvider` | `FlowLedger.SharedKernel.Encryption` | `CurrentKekId`, `Wrap(dek, aad)`, `Unwrap(wrapped, aad)`. The KEK never leaves the provider: you wrap and unwrap a 32-byte data key remotely. |
| `IKeyProviderFactory` | same namespace | `Name` and `Create(settings)`, so the provider can be chosen by configuration. |
| `TenantEncryption:Provider` | configuration | `local` (default) or the `Name` of a registered factory (case-insensitive). |
| `TenantEncryption:ProviderSettings:*` | configuration | Free-form settings handed to `Create` as a flat dictionary (`Address`, `Auth:Role`, ...). Put secrets in environment variables or mounted files, as for the KEK. |
| `KeyProviderContractTests` | `tests/FlowLedger.Infrastructure.Tests/Encryption` | The behavioural contract. Subclass it with four factory methods and your provider is held to the same rules as `LocalKeyProvider`. |

### Providers and key rings

| Selection (`TenantEncryption:Provider`) | Status | Notes |
| --- | --- | --- |
| `local` (default; env `TenantEncryption__Kek`, or `TenantEncryption__KekFile`) | built in | Behaviour unchanged for every existing config. |
| `<your factory Name>` | plugin | Any `IKeyProviderFactory` registered in DI. An unknown name fails startup and lists the registered names. |
| HashiCorp Vault Transit, cloud KMS (AWS, Azure, GCP) | future plugs | Not implemented here; build them as plugins on the points above (tracked on #314). |

`Secrets__EncryptionKey` (Home Assistant and integration secrets, SecretBox) is a separate key ring with its own rotation procedure
([key-rotation runbook](../runbooks/key-rotation.md)). It is not behind `IKeyProvider`; only the tenant-DEK KEK is pluggable today.

To plug one in, build it in an assembly of your own, register the factory before the host starts
(`services.AddSingleton<IKeyProviderFactory, MyVaultFactory>()`), and set:

```
TenantEncryption__Enabled=true
TenantEncryption__Provider=vault
TenantEncryption__ProviderSettings__Address=https://vault.internal:8200
```

With a non-`local` provider `TenantEncryption:Kek`, `:KekPrevious` and `:KekFile` are **ignored**, the factory is resolved on first use, and at startup the host
wraps and unwraps a random key once (`KeyProviderSelfTestService`) and refuses to start if that fails or if the provider reports a different KEK id than the
one it wrapped under. An unknown name, or two factories with the same name, is also a startup failure with the registered names listed.

What a provider must guarantee (the contract tests check each of these):

* **Wrap binds the additional data.** `Unwrap` with different `aad`, or a modified blob, must throw `CryptographicException`; callers handle exactly that type.
* **`WrappedKey.KekId` is the id of the key that wrapped it, and `CurrentKekId` names the key new wraps use.** The id is stored next to every wrapped DEK in
  `directory.tenant_keys.kek_id`, so it must be stable across restarts and replicas (a key ARN or version id, not a process-local counter) and is not secret.
* **Rotation:** after you move to a new current key, wraps made under previous keys must still unwrap (that is what `--key-rotate-kek` relies on); an id the
  provider does not know must throw `CryptographicException`, not return garbage.
* **Randomised and thread-safe.** The same DEK wrapped twice gives different blobs; the provider is a singleton called from many threads.
* **Synchronous.** EF value converters are, so the interface is. Keep calls short and bounded (the DEK cache means about one unwrap per tenant and version per
  `DekCacheTtl`), and set client timeouts: a hung KMS call stalls the request that needs a key.
* **Never log or return the KEK**, and keep DEK plaintext out of exception messages.

What does not change when you swap the provider: the key hierarchy, the stored wrapped-DEK format (`WrappedKey.Blob` is opaque to FlowLedger, so a provider
may use any encoding), `--key-rotate-kek` (the "current KEK" is whatever your provider reports), DEK rotation, crypto-shred and the DEK cache TTL.
**Moving an existing install from `local` to a KMS** is a re-wrap, not a re-encryption: it needs a provider that can still unwrap the old `local` KEK id (for
example a composite that delegates unknown ids to a `LocalKeyProvider` holding the old KEK) so that `--key-rotate-kek` can re-wrap every DEK under the new
KEK; keep the old KEK escrowed until the command reports 0 remaining. Not provided here, and not tested against any real KMS.

Still local, by design: the **directory key** (`TenantProtection:DirectoryKey`) is not behind this interface.

## Not covered yet

Tracked on issue #314; each needs a design or infrastructure decision first, so none of them is in this slice.

* **A shipped KMS or Vault Transit key provider.** The extension point exists (see above) but no hosted provider is included: the KEK of the default provider is
  read from settings or a file and lives in process memory. A hosted provider would keep the KEK out of the process and would also make the per-unwrap audit
  meaningful on the provider side.
* **KMS-held directory key and a directory-key re-key migration.** See above: there is no command today, and the key is read from settings or a file.
* **Separate `BYPASSRLS` connection pool** for the few legitimate unscoped consumers, and the RLS unscoped-mode session setting review.
* **Guaranteed delivery of the `dek.unwrap` audit.** Needs a durable outbox (or a synchronous, blocking append, which the encryption hook cannot do). The
  current delivery is best effort, as described above.
* **Cross-process DEK cache invalidation.** Today the TTL is the bound; an active signal (for example a version check on the key store, at the price of a
  directory read per use) was not added because it trades the hot path for a window you can already close with a restart.
