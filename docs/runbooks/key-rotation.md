# Runbook: key and secret rotation

Procedures that already exist are linked rather than repeated.

| Secret | Procedure |
|---|---|
| `API__KEY` | [production.md](../self-hosting/production.md#rotating-api__key-without-downtime): rotate on `api` and `web` together |
| `Mx__ApiKey`, `Mx__ClientId`, `Mx__WebhookSecret` | [production.md](../self-hosting/production.md#rotating-mx__apikey--mx__clientid--mx__webhooksecret) |
| `POSTGRES_PASSWORD` | Change the role password in Postgres (`ALTER ROLE flowledger PASSWORD '...'`), update `.env` / secrets manager, restart `api` and `worker`. Not exercised by tests. |
| OIDC client secret | Rotate in the IdP, update `Auth__Oidc__ClientSecret`, restart `web` |
| `Api__TenantSigningKey` | Set the same new value on `api` and `web` and restart both together |
| Restic repository password | See below |
| SimpleFIN access URL | Claim a new token with `scripts/simplefin-claim.ps1`, update `SimpleFin__AccessUrl`, restart `api` and `worker`, then disable the old one in the Bridge |
| Quiltt keys / webhook secret | Rotate in the Quiltt dashboard, update `Quiltt__ApiKeySecret` / `Quiltt__WebhookSecret`, restart `api` and `worker` |

## `Secrets__EncryptionKey` (and legacy `HomeAssistant__EncryptionKey` / `Integrations__EncryptionKey`)

Stored webhook URLs and integration credentials are sealed with AES-256-GCM in a **v2 envelope**
(`v2:{keyId}:{base64}`): the key id is the first 4 bytes of SHA-256(key), and the tenant, purpose and (for integrations) row id are
bound in as authenticated data, so a value copied to another tenant or row fails to open. Older `v1:` values remain readable.

Key resolution (api and worker must agree):

- **Seal with** `Secrets__EncryptionKey`, else `Integrations__EncryptionKey` / `HomeAssistant__EncryptionKey` (the legacy names).
- **Open with** that key plus `Secrets__EncryptionKeyPrevious` (comma separated, unparsable entries are ignored) plus both legacy keys.

Rotation without re-entering anything:

1. Generate a new key (`openssl rand -base64 32`). Set `Secrets__EncryptionKey=<new>` and `Secrets__EncryptionKeyPrevious=<old>` on `api` and `worker`, restart.
   Every existing value still opens (v1 via the previous/legacy key, v2 by key id); new writes use the new key.
2. As the household admin, call `POST /api/data/reencrypt-secrets` (needs `X-Admin-Token` when `DataAdmin__Key` is set). It rewrites every
   value as v2 under the new key and reports `resealed`, `alreadyCurrent`, `unreadable`. It is idempotent; unreadable values are never overwritten.
3. When `unreadable` is 0, remove `Secrets__EncryptionKeyPrevious` (and the legacy keys) and restart.
4. If a key was compromised, also rotate the underlying secrets at their source: the old ciphertext is exposed.

Covered by `SecretBoxTests` (AAD binding, v1 compatibility, rotation, idempotent re-encryption).

## Ledger tenant id re-key (`--tenant-rekey`, flag-off)

Moves a tenant's ledger id from its legacy random id to `HMAC(directory key, tenant_ref)`, or back. Design, what the id is bound into and the evidence:
[ADR 0023 P7 addendum](../adr/0023-p7-ledger-rekey-addendum.md). It is **not** a way to rotate `TenantProtection:DirectoryKey` (never change that after populating). Prod is a user action; nothing runs by itself.

Before you start

1. A verified backup you have actually restored once (see [restore.md](restore.md)); the command takes its own verified snapshot too, but your restore drill is the proof.
2. Escrowed: the KEK, the directory key, and `Secrets__EncryptionKey` (the tool re-seals Home Assistant and integration secrets and refuses if they do not open with the configured key).
3. Run the drill on a copy first: `FLOWLEDGER_REKEY_DRILL_BACKUP=<backup folder> dotnet test tests/FlowLedger.Infrastructure.Tests --filter RestoredBackupRekeyDrill` restores the folder into a throwaway container and exercises re-key, reads and rollback. It never touches a running database.
4. `--directory-populate` has run, and `--column-encryption-verify` is clean when column encryption is on.

Run (per tenant; the household tenant is refused by design)

```
dotnet FlowLedger.Api.dll --tenant-rekey <tenant_ref> --dry-run                 # counts only, writes nothing
TenantProtection__LedgerRekey=true dotnet FlowLedger.Api.dll --tenant-rekey <tenant_ref> [--offline] --artifact-dir /secure/rekey-artifacts
```

* Sharding **on**: the tenant is fenced through the shard directory (waits the shard cache TTL, at least 30 s); api and worker keep serving everyone else.
* Sharding **off**: stop the api and worker, pass `--offline`, start them after. There is no directory fence in that mode.
* Exit 3 means the verification failed and the shard transaction rolled back; the tenant is unfenced and unchanged. Exit 1 after the fence: re-run the same command.
* Afterwards the old id is refused with a 401 (stale sessions sign in again and land on the new id). Raw archive objects stay under the old id folder (see the ADR); erasing the tenant also clears that folder, as long as the directory still holds `legacy_tenant_id`.

Rollback: the same command with `--rollback`. It needs `legacy_tenant_id` and the old DEK rows, so keep both until you are sure. If the command itself is the problem, the snapshots it
printed (`prerekey-host-*`, `prerekey-shard-*`, `prerekey-directory-*`) restore the three databases together (same cycle, see [restore.md](restore.md)).

## Restic password

Changing the repository password uses restic's own tooling (`restic key add` then `restic key remove`) against the repository,
with the same `B2_*` credentials. Do not remove the old key before the new one has restored a snapshot successfully. This
procedure is restic's, not FlowLedger's, and is not covered by FlowLedger tests. Losing every password makes the off-site backups unreadable.

## Pluggable KEK provider

The tenant KEK is resolved through `TenantEncryption:Provider` (`local` by default; Vault or a cloud KMS can be added as a plugin). See [Writing a key provider](../self-hosting/key-management.md#writing-a-key-provider). `Secrets__EncryptionKey` above is separate and not provider-backed.
