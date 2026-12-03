# Open-signup stack: Compose and AppHost wiring

Everything here is **opt-in and off by default**. `docker compose --profile full up` with the unchanged `docker-compose.yml` and `.env` behaves exactly as before: same services, the same single `flowledger` superuser connection, none of the settings below. CI proves it (`compose-default-off` job, `eng/ci/compose-default-off-check.sh`).

This page wires the pieces that the security and billing work (ADR 0022, 0023, 0024; issue #311) left to the operator: separate databases and roles, and the new configuration. The order in which to switch features on, and the rehearsal, are in [open-signup-rollout.md](open-signup-rollout.md). The feature guides are [public-signup.md](public-signup.md), [billing.md](billing.md), [setup-wizard.md](setup-wizard.md) and [database.md](database.md).

## What the overlays add

```bash
sh deploy/open-signup/gen-secrets.sh                      # ./secrets/* (gitignored), never overwrites
cp .env.example .env                                      # then fill the open-signup section
docker compose -f docker-compose.yml -f docker-compose.open-signup.yml --profile full up --build -d
# with ledger shards as well:
docker compose -f docker-compose.yml -f docker-compose.open-signup.yml -f docker-compose.shards.yml --profile full up --build -d
```

| Store | Database | Login role | Used by | Connection string key |
|---|---|---|---|---|
| Ledger (primary shard) runtime | `flowledger` | `flowledger_app` (LOGIN NOSUPERUSER **NOBYPASSRLS**, DML only) | api, worker | `ConnectionStrings:flowledger` |
| Ledger migrations | `flowledger` | `flowledger_migrator` (owns the tables, runs DDL and the RLS policies) | `migrate` only | `ConnectionStrings:flowledger-migrator` |
| Tenant directory (also billing, setup) | `flowledger_directory` | `flowledger_directory` | api, worker, migrate | `ConnectionStrings:directory` |
| Identity (local accounts) | `flowledger_identity` | `flowledger_identity` | web only | `ConnectionStrings:identity` |
| Shard `<name>` runtime / migrations | `flowledger_shard_<name>` | `flowledger_shard_<name>` / `flowledger_migrator_shard_<name>` | api, worker / migrate | `ConnectionStrings:flowledger-shard-<name>` / `ConnectionStrings:flowledger-migrator-shard-<name>` |

Every role has its own password and its own database, so a leaked connection string exposes one store. The application refuses two shards that share a user or database, a directory that equals the ledger, and an identity string that equals the ledger string.

`db-init` is a one-shot service (`deploy/open-signup/init-db.sh`) that runs as the Postgres superuser before `migrate`. It is **idempotent**: roles are created when missing and always re-aligned (attributes and password), databases are created when missing, grants and default privileges are re-applied. It works on a brand-new volume and on an existing one (an `initdb.d` script would only run on an empty volume). Run it any time: `docker compose ... run --rm db-init`. Rotating a role password is: change it in `.env`, `docker compose ... up -d` (db-init re-aligns the role, the apps get the new string).

### Existing install: handing the ledger to the migrator role

A stack that already holds data has tables owned by the `flowledger` superuser, which the migrator role cannot alter. Once, before enabling `TenantProtection__RowLevelSecurity`, set `FLOWLEDGER_REASSIGN_LEDGER=true`, run `docker compose ... run --rm db-init`, then set it back to `false`. This changes the owner of the tables, views and independent sequences in the `public` schema of the ledger database to `flowledger_migrator` (it cannot use `REASSIGN OWNED`, which Postgres refuses for the bootstrap superuser). Take a backup first ([backups-and-recovery.md](backups-and-recovery.md)); rollback is `ALTER ... OWNER TO flowledger` per object, or restoring that backup. Types and functions you created by hand are not touched.

## Settings that are forwarded

The overlay forwards each setting to the processes that read it, from `.env` (names are the .NET keys with `__`). Unset means the code default (off/Closed/Disabled); booleans and numbers that the binder cannot read when empty are given their code default explicitly.

| Setting | api | web | worker | migrate | Notes |
|---|---|---|---|---|---|
| `Signup__Mode`, `Signup__AllowedEmails__0..1`, `Signup__AllowedEmailDomains__0..1` | yes | yes | | | Closed (default), Invite, Open. The api enforces the same invite list |
| `Signup__PublicBaseUrl`, `BreachCheck`, `Captcha__*`, `Throttle__*` | | yes | | | The captcha secret is the file `captcha_secret` |
| `Email__Smtp__*` | | yes | | | The password is the file `smtp_password` (`PasswordFile`) |
| `Auth__External__<Provider>__*` | | yes | | | Client secrets come from `.env` (the code reads them from the environment only) |
| `Billing__Mode` | yes | **yes** | | | Read by **both**: the api gates features, the web shows the page. A mismatch is safe but hides the UI |
| `Billing__BasePlan__PriceId`, `AddOns__0`, `Packages__0/1__PriceId`, `Connectivity__PriceId`, `Stripe__*` (incl. `AutomaticTax`) | yes | | | | Package and add-on ids are matched by position in `appsettings.json` (0 = business, 1 = premium; add-on 0 = tax). Stripe keys come from `.env` |
| `TenantProtection__*`, `TenantEncryption__*` | yes | | yes | yes | Directory key and KEK are the files `directory_key` and `tenant_kek` |
| `Setup__Enabled`, `Setup__IgnorePersisted` | yes | yes | yes | yes | The setup wizard (`/setup`) |

Notes:

- **Least privilege.** SMTP and OAuth secrets reach the web container only; Stripe keys reach the api only; the identity connection string reaches the web only. The web container joins a dedicated internal `identity` network that only postgres and the web UI share, so it reaches its identity database and nothing else on the backend (no Redis, no ledger or directory credentials); it keeps `frontend` for the api and outbound SMTP, OAuth and captcha calls.
- **Household tenant id.** With sign-in on (`Signup__Mode` Invite/Open) the web UI refuses to start while `API__TENANTID` is the well-known `00000000-0000-0000-0000-000000000001` on a new install. Set `API__TENANTID` to a random GUID and `API__TENANTSIGNINGKEY` (see [upgrading.md](upgrading.md)).
- **Billing needs the directory:** `Billing__Mode=Enabled` requires `TenantProtection__Directory=true` (billing tables live in the directory store). Use Stripe **test** keys (`sk_test_...`) until the Stripe step of [setup-wizard.md](setup-wizard.md) is done; never put a live key in a file that is committed.
- **Sharding** needs the directory (`TenantProtection__Sharding=true` together with `TenantProtection__Directory=true`). `docker-compose.shards.yml` adds one example shard `two`; copy its blocks for more. Nothing is routed to a shard until you move a tenant (`--shard-move`, [database.md](database.md)).

## Secrets

Nothing secret is written in a compose file. There are two channels:

1. **Files** (preferred, mounted read-only at `/run/secrets/<name>` as Docker secrets from `${FLOWLEDGER_SECRETS_DIR:-./secrets}`, which is gitignored): `directory_key` (`TenantProtection:DirectoryKeyFile`), `tenant_kek` (`TenantEncryption:KekFile`), `smtp_password` (`Email:Smtp:PasswordFile`), `captcha_secret` (`Signup:Captcha:SecretKeyFile`). `deploy/open-signup/gen-secrets.sh` creates them. **Back up `directory_key` and `tenant_kek` with the database** and keep them in a secret store: losing either makes the data they protect unreadable.
2. **`.env`** (gitignored, referenced as `${VAR}`): the database role passwords, Stripe keys and OAuth client secrets, because the application can only read those from the environment. Keep `.env` mode 0600.

Permissions of the secret files: `gen-secrets.sh` creates the directory 0700 and each file 0640 owned by you with the group of the container user (gid 1654; override with `FLOWLEDGER_APP_GID`). Nothing is world-readable: the container reads the bind-mounted file through its group and you keep read access for backups. Changing the group needs root, so the script runs `sudo -n chgrp` when it is not root; if that is impossible it leaves the files 0600 and prints the command to run (the containers cannot read them until you do). Compose's `uid`/`gid`/`mode` on file secrets are ignored for bind-mounted files, so the host permissions are what count.

## Aspire AppHost (dev loop)

The AppHost forwards the same sections when its configuration (user-secrets, environment) defines them, and creates nothing otherwise:

```bash
cd src/FlowLedger.AppHost
dotnet user-secrets set "TenantProtection:Directory" "true"        # also creates the "directory" database and references it from api + worker
dotnet user-secrets set "TenantProtection:DirectoryKeyFile" "C:\secrets\directory.key"
dotnet user-secrets set "Billing:Mode" "Enabled"                    # forwarded to api AND web; the rest of Billing:* goes to the api
dotnet user-secrets set "Email:Smtp:Host" "smtp.example.com"        # with Signup:Mode on; Signup:Captcha:*, Signup:Throttle:* likewise
```

`TenantProtection`, `TenantEncryption`, `Setup` and `Billing` (api) are forwarded verbatim, so a new key under them needs no AppHost change. Aspire's Postgres container has one superuser, so the role split is opt-in: put explicit strings under `FlowLedger:ConnectionStrings:<name>` (for example `flowledger`, `flowledger-migrator`, `flowledger-shard-two`, `flowledger-migrator-shard-two`, `directory` for api/worker and `identity` for web). The roles themselves are created the same way as in compose: `deploy/open-signup/init-db.sh` against that server.

## Verifying

- `docker compose -f docker-compose.yml -f docker-compose.open-signup.yml --profile full config` renders the stack (it fails fast naming any missing password).
- CI (`.github/workflows/docker.yml`): `compose-default-off` renders the base file and fails on any open-signup key; `compose-open-signup-smoke` brings the stack up with sign-up, billing (Stripe test placeholders), directory, row-level security and a shard on, then `eng/ci/compose-open-signup-asserts.sh` checks the roles (`NOSUPERUSER NOBYPASSRLS`, no DDL for the runtime role, zero rows without a tenant), the database owners, forced RLS on the ledger and the shard, that the directory and identity stores are migrated, that `db-init` is a no-op the second time, and `Billing__Mode` on api and web.
- Not covered by CI, operator only: real SMTP delivery, social provider consoles, a live Stripe account and webhook, and TLS in front of the web UI. See [open-signup-rollout.md](open-signup-rollout.md).
