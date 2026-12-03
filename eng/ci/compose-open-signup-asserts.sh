#!/bin/sh
# Assertions for the open-signup compose smoke (issue #311), run AFTER `docker compose ... up --wait` with the open-signup and shards overlays.
# It proves the wiring, not just that containers started:
#   * db-init and migrate exited 0, and db-init is idempotent (a second run also exits 0);
#   * the runtime role is LOGIN NOSUPERUSER NOBYPASSRLS and cannot run DDL; the migrator owns the ledger tables; every store has its own role;
#   * row-level security is enabled and forced on tenant tables of the ledger AND of the shard (the --migrate run applied the policies);
#   * the directory, identity and shard databases exist, are migrated, and are owned by their own roles;
#   * the api, web and worker are healthy and the billing route exists (401 anonymous) with Billing__Mode=Enabled on api AND web.
# Environment: DC (the full `docker compose ...` command prefix), API_URL (default http://127.0.0.1:5001), WEB_URL (default http://127.0.0.1:5002).
set -eu
: "${DC:?DC must hold the docker compose command prefix}"
API_URL="${API_URL:-http://127.0.0.1:5001}"
WEB_URL="${WEB_URL:-http://127.0.0.1:5002}"
fail() { echo "::error::$*" >&2; exit 1; }
psql_su() { $DC exec -T postgres psql -U flowledger -d "$1" -v ON_ERROR_STOP=1 -tA -c "$2"; }
# The chiseled app images have no shell or printenv, so read a container's environment from its configuration.
container_env() { docker inspect --format '{{range .Config.Env}}{{println .}}{{end}}' "$($DC ps -q "$1")" | sed -n "s/^$2=//p"; }
exit_code() { docker inspect --format '{{.State.ExitCode}}' "$($DC ps -a -q "$1")"; }

[ "$(exit_code db-init)" = "0" ] || { $DC logs db-init; fail "db-init did not exit 0"; }
[ "$(exit_code migrate)" = "0" ] || { $DC logs migrate; fail "migrate did not exit 0"; }
$DC run --rm --no-deps db-init >/dev/null || fail "db-init is not idempotent: the second run failed"
echo "ok  db-init and migrate exited 0; db-init re-run is a no-op"

attrs=$(psql_su postgres "select rolname||':'||rolsuper||':'||rolbypassrls||':'||rolcanlogin from pg_roles where rolname like 'flowledger_%' order by 1")
echo "$attrs"
for role in flowledger_app flowledger_migrator flowledger_directory flowledger_identity flowledger_shard_two flowledger_migrator_shard_two; do
  echo "$attrs" | grep -qx "$role:false:false:true" || fail "role $role must exist as LOGIN NOSUPERUSER NOBYPASSRLS"
done
echo "ok  every role is LOGIN NOSUPERUSER NOBYPASSRLS"

owner=$(psql_su postgres "select datname||'='||pg_get_userbyid(datdba) from pg_database where datname like 'flowledger_%' order by 1")
echo "$owner" | grep -qx 'flowledger_directory=flowledger_directory' || fail "directory database must be owned by flowledger_directory"
echo "$owner" | grep -qx 'flowledger_identity=flowledger_identity' || fail "identity database must be owned by flowledger_identity"
echo "$owner" | grep -qx 'flowledger_shard_two=flowledger_migrator_shard_two' || fail "shard database must be owned by its migrator role"
echo "ok  directory, identity and shard databases are owned by their own roles"

[ "$(psql_su flowledger "select count(*) from pg_tables where schemaname='public' and tablename='transactions' and tableowner='flowledger_migrator'")" = "1" ] \
  || fail "ledger tables must be owned by flowledger_migrator (fresh stack) - see docs/self-hosting/open-signup-compose.md for an existing install"
for db in flowledger flowledger_shard_two; do
  n=$(psql_su "$db" "select count(*) from pg_class c join pg_namespace n on n.oid=c.relnamespace where n.nspname='public' and c.relkind='r' and c.relrowsecurity and c.relforcerowsecurity")
  [ "$n" -gt 0 ] || fail "row-level security is not enabled and forced on any table of $db"
  echo "ok  $db: $n tables with forced row-level security"
done
dirtables=$(psql_su flowledger_directory "select count(*) from pg_tables where schemaname not in ('pg_catalog','information_schema')")
[ "$dirtables" -gt 0 ] || fail "the directory database has no tables: the directory migration did not run"
idtables=$(psql_su flowledger_identity "select count(*) from pg_tables where schemaname not in ('pg_catalog','information_schema')")
[ "$idtables" -gt 0 ] || fail "the identity database has no tables: the web start-up migration did not run"
echo "ok  directory ($dirtables tables) and identity ($idtables tables) are migrated"

# The runtime role must really be unable to change the schema, and must see rows only through its tenant (no tenant set -> zero rows).
pw=$(container_env api ConnectionStrings__flowledger | sed -n 's/.*Password=\([^;]*\).*/\1/p')
[ -n "$pw" ] || fail "could not read the api runtime password"
if $DC exec -T -e PGPASSWORD="$pw" postgres psql -h postgres -U flowledger_app -d flowledger -v ON_ERROR_STOP=1 -tA -c "create table rls_probe(x int)" >/dev/null 2>&1; then
  fail "the runtime role could run DDL"
fi
rows=$($DC exec -T -e PGPASSWORD="$pw" postgres psql -h postgres -U flowledger_app -d flowledger -v ON_ERROR_STOP=1 -tA -c "select count(*) from transactions" | tr -d '[:space:]')
[ "$rows" = "0" ] || fail "the runtime role without a tenant must see zero transaction rows, saw $rows"
echo "ok  runtime role: no DDL, zero rows without a tenant"

curl -sf "$API_URL/ready" >/dev/null || fail "api /ready is not 200"
curl -sf "$WEB_URL/alive" >/dev/null || fail "web /alive is not 200"
code=$(curl -s -o /dev/null -w '%{http_code}' "$API_URL/api/billing/status")
[ "$code" = "401" ] || fail "GET /api/billing/status must be 401 anonymous with Billing__Mode=Enabled (route mapped), got $code"
for svc in api web; do
  [ "$(container_env "$svc" Billing__Mode)" = "Enabled" ] || fail "Billing__Mode must be Enabled on $svc"
done
echo "ok  api ready, web alive, billing route mapped, Billing__Mode set on api and web"

# The web UI must not share the backend network (redis, ledger): only frontend and the internal identity network.
nets=$(docker inspect --format '{{range $k, $v := .NetworkSettings.Networks}}{{$k}} {{end}}' "$($DC ps -q web)")
case "$nets" in *_backend*) fail "web must not be attached to the backend network (attached to: $nets)" ;; esac
case "$nets" in *_identity*) ;; *) fail "web must be attached to the identity network (attached to: $nets)" ;; esac
echo "ok  web networks: $nets"

# No secret file may be world-readable on the host (SECRETS_DIR is set by CI; skipped when unset).
if [ -n "${SECRETS_DIR:-}" ]; then
  for f in "$SECRETS_DIR"/*; do
    mode=$(stat -c %a "$f")
    case "$mode" in *[0-7]0) ;; *) fail "secret file $f has mode $mode (must not be readable by others)" ;; esac
    case "$mode" in ??[1-7]|??[1-7]*) fail "secret file $f has mode $mode" ;; esac
  done
  echo "ok  secret files are not world-readable"
fi
