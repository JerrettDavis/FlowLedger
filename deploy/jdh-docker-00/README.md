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
