# FlowLedger on jdh-docker-00

Layout on the host: `~/stacks/flowledger/{repo/, .env, .provider.env}`; `repo/` is a clone of this repository.

- **URL:** https://flowledger.jerrettdavis.com (LAN only: internal DNS CNAME to `jdh-docker-00`; Traefik terminates TLS, Authentik signs users in).
- **Auto-update:** merges to `master` publish `ghcr.io/jerrettdavis/flowledger-{api,web,worker}:edge` (plus `sha-<short>`) after CI passes; Watchtower
  polls every 5 minutes and recreates only containers labelled `com.centurylinklabs.watchtower.enable=true`. The api applies pending migrations on start.
  Dependabot auto-merges therefore deploy unattended: watch `docker logs flowledger-watchtower-1`.
- **Not auto-updated:** this directory. After changing `deploy/`, `git pull` in `repo/` and re-run the `up -d` below.

```bash
cd ~/stacks/flowledger/repo
docker compose -f docker-compose.yml -f deploy/jdh-docker-00/compose.server.yml --profile full --env-file ../.env up -d
```

**Roll back** an image: set `FLOWLEDGER_TAG=sha-<short>` in `.env`, re-run the command. (Watchtower follows `edge` only while the tag is `edge`.)
A migration that narrows data is refused unless `Database__AllowDestructiveMigrations=true` is set for one start, after a backup.

**Never run the dev AppHost against this database**: two workers syncing SimpleFIN would split the data.

## Sign-in (Authentik) settings that matter

Configured in Authentik, not in this repo; recorded here because a wrong value only shows up as `/auth/failed`.

- **Application launch URL** must be `https://flowledger.jerrettdavis.com/`. Empty falls back to the provider's first redirect URI
  (a `localhost` dev URI).
- **Redirect URIs** (strict): `https://flowledger.jerrettdavis.com/signin-oidc` and `/signout-callback-oidc`.
- **Email scope** must send `email_verified: true`. Authentik's default `email` mapping hard-codes `false`, and FlowLedger rejects any
  login whose email is unverified or not in `Auth__Oidc__AllowedEmails__*`. The provider uses a custom mapping
  (`"email": request.user.email, "email_verified": bool(request.user.email)`).
- **Directory email:** AD users must have `mail` set (`Set-ADUser <user> -EmailAddress ...`); the LDAP source's mail mapping falls back
  to the UPN. `scripts/dc-*.ps1` hold the DC-side setup (DNS CNAME, LDAPS, SSH).
