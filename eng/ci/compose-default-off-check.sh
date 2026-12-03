#!/bin/sh
# Default-off proof for issue #311: the BASE docker-compose.yml (no overlay) must not know anything about the open-signup stack. Run from the repo root;
# needs docker compose but no images and no running stack. Fails if the rendered base configuration mentions a database role, store, flag or
# service that only the opt-in overlays (docker-compose.open-signup.yml, docker-compose.shards.yml) may introduce.
set -eu
export POSTGRES_PASSWORD=ci_default_off_pw API__KEY=ci_default_off_key
rendered=$(docker compose -f docker-compose.yml --profile full --profile infra config)

for forbidden in 'Signup__' 'Auth__External__' 'Email__Smtp__' 'Billing__' 'TenantProtection__' 'TenantEncryption__' 'Setup__' \
                 'ConnectionStrings__directory' 'ConnectionStrings__identity' 'flowledger-migrator' 'flowledger-shard-' \
                 'flowledger_app' 'flowledger_migrator' 'db-init' '/run/secrets'; do
  if printf '%s\n' "$rendered" | grep -q -- "$forbidden"; then
    echo "::error::default compose mentions '$forbidden': the base file must stay unchanged without the open-signup overlay" >&2
    exit 1
  fi
done

services=$(docker compose -f docker-compose.yml --profile full --profile infra config --services | sort | tr '\n' ' ')
[ "$services" = "api migrate postgres redis web worker " ] || { echo "::error::unexpected base service set: $services" >&2; exit 1; }

# The ledger still connects as the single superuser the base file always used.
printf '%s\n' "$rendered" | grep -q 'Username=flowledger;' || { echo "::error::base ledger connection string changed" >&2; exit 1; }

# The overlay on its own must refuse to render without its passwords (nothing is silently defaulted to a weak value).
if docker compose -f docker-compose.yml -f docker-compose.open-signup.yml --profile full config >/dev/null 2>&1; then
  echo "::error::the open-signup overlay rendered without FLOWLEDGER_*_PASSWORD set" >&2
  exit 1
fi
echo "ok  base compose is unchanged: no open-signup keys, same services, superuser ledger string; overlay requires its passwords"
