#!/bin/sh
# FlowLedger open-signup database bootstrap (ADR 0022 / 0023; issue #311). IDEMPOTENT: safe to run on every `compose up`.
#
# Run by the one-shot `db-init` service of docker-compose.open-signup.yml as the Postgres superuser. It creates (or, when they exist,
# re-aligns) the databases and login roles the open-signup stack needs, so no role ever shares credentials with another store:
#
#   flowledger_migrator  owns the ledger tables, runs DDL and RLS policies; used ONLY by `--migrate` (ConnectionStrings:flowledger-migrator)
#   flowledger_app       runtime role of the ledger: LOGIN NOSUPERUSER NOBYPASSRLS, DML only (ConnectionStrings:flowledger)
#   flowledger_directory owner of the tenant directory database (ConnectionStrings:directory)
#   flowledger_identity  owner of the local-account (identity) database, never the ledger (ConnectionStrings:identity)
#   per shard <name>:    database flowledger_shard_<name>, runtime role flowledger_shard_<name>, migrator flowledger_migrator_shard_<name>
#
# Inputs (environment, set by compose from .env; passwords are hex strings, never printed):
#   PGHOST PGUSER PGPASSWORD                      superuser connection
#   FLOWLEDGER_APP_PASSWORD FLOWLEDGER_MIGRATOR_PASSWORD FLOWLEDGER_DIRECTORY_PASSWORD FLOWLEDGER_IDENTITY_PASSWORD
#   LEDGER_DB (default flowledger) DIRECTORY_DB (flowledger_directory) IDENTITY_DB (flowledger_identity)
#   SHARDS                                        space or comma separated shard names (optional, a-z0-9_-, start with a letter)
#   SHARD_<NAME>_APP_PASSWORD SHARD_<NAME>_MIGRATOR_PASSWORD   per shard, NAME upper-cased with '-' as '_'
#   REASSIGN_LEDGER=true                          existing install only: move ownership of the ledger objects to the migrator role
set -eu

: "${PGHOST:?PGHOST is required}"
: "${PGUSER:?PGUSER is required}"
: "${PGPASSWORD:?PGPASSWORD is required}"
LEDGER_DB="${LEDGER_DB:-flowledger}"
DIRECTORY_DB="${DIRECTORY_DB:-flowledger_directory}"
IDENTITY_DB="${IDENTITY_DB:-flowledger_identity}"
export LEDGER_DB DIRECTORY_DB IDENTITY_DB

need() {
  eval "value=\${$1:-}"
  if [ -z "$value" ]; then
    echo "db-init: $1 is required (see .env.example, open-signup section)." >&2
    exit 1
  fi
}
need FLOWLEDGER_APP_PASSWORD
need FLOWLEDGER_MIGRATOR_PASSWORD
need FLOWLEDGER_DIRECTORY_PASSWORD
need FLOWLEDGER_IDENTITY_PASSWORD

# Wait until the server accepts connections (compose already gates on its healthcheck; this covers a plain `docker run`).
i=0
until psql -d postgres -qAt -c 'select 1' >/dev/null 2>&1; do
  i=$((i + 1))
  [ "$i" -le 30 ] || { echo "db-init: postgres is not reachable at $PGHOST" >&2; exit 1; }
  sleep 2
done

# ensure_role <role-name> <password-env-var> : create LOGIN NOSUPERUSER NOBYPASSRLS, then (re)set the attributes and password.
# \getenv keeps passwords out of the process list; format(%I/%L) quotes identifiers and literals.
ensure_role() {
  ROLE_NAME="$1" ROLE_PASSWORD_VAR="$2" psql -d postgres -v ON_ERROR_STOP=1 -qAt <<'SQL'
\getenv role ROLE_NAME
\getenv pwvar ROLE_PASSWORD_VAR
\getenv pw :pwvar
SELECT format('CREATE ROLE %I LOGIN', :'role') WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'role') \gexec
SELECT format('ALTER ROLE %I WITH LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD %L', :'role', :'pw') \gexec
SQL
}

# ensure_database <database> <owner-role> [force-owner] : create when missing; re-own an existing one only when asked.
ensure_database() {
  DB_NAME="$1" DB_OWNER="$2" DB_FORCE_OWNER="${3:-false}" psql -d postgres -v ON_ERROR_STOP=1 -qAt <<'SQL'
\getenv db DB_NAME
\getenv owner DB_OWNER
\getenv force DB_FORCE_OWNER
SELECT format('CREATE DATABASE %I OWNER %I', :'db', :'owner') WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'db') \gexec
SELECT format('ALTER DATABASE %I OWNER TO %I', :'db', :'owner') WHERE :'force' = 'true' \gexec
SELECT format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', :'db') \gexec
SELECT format('GRANT CONNECT ON DATABASE %I TO %I', :'db', :'owner') \gexec
SQL
}

# grant_ledger <database> <runtime-role> <migrator-role> [reassign] : the runtime role gets DML only; the migrator owns what it creates.
grant_ledger() {
  LG_DB="$1" LG_APP="$2" LG_MIG="$3" LG_REASSIGN="${4:-false}" psql -d "$1" -v ON_ERROR_STOP=1 -qAt <<'SQL'
\getenv app LG_APP
\getenv mig LG_MIG
\getenv db LG_DB
\getenv reassign LG_REASSIGN
SELECT format('REVOKE CONNECT ON DATABASE %I FROM PUBLIC', :'db') \gexec
SELECT format('GRANT CONNECT ON DATABASE %I TO %I, %I', :'db', :'app', :'mig') \gexec
SELECT format('GRANT USAGE ON SCHEMA public TO %I', :'app') \gexec
SELECT format('GRANT USAGE, CREATE ON SCHEMA public TO %I', :'mig') \gexec
-- An existing install owns its tables as the superuser: re-own them so the migrator can alter them (opt in with REASSIGN_LEDGER=true).
-- (REASSIGN OWNED cannot be used: the bootstrap superuser owns system objects.) Sequences owned by a column follow their table.
SELECT format('ALTER %s %I.%I OWNER TO %I',
         CASE c.relkind WHEN 'v' THEN 'VIEW' WHEN 'm' THEN 'MATERIALIZED VIEW' WHEN 'S' THEN 'SEQUENCE' ELSE 'TABLE' END,
         n.nspname, c.relname, :'mig')
  FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
 WHERE :'reassign' = 'true' AND n.nspname = 'public' AND c.relkind IN ('r', 'p', 'v', 'm', 'S')
   AND c.relowner <> (SELECT oid FROM pg_roles WHERE rolname = :'mig')
   AND NOT (c.relkind = 'S' AND EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = c.oid AND d.deptype IN ('a', 'i')))
 ORDER BY c.relkind = 'S' \gexec
SELECT format('GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO %I', :'app') \gexec
SELECT format('GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO %I', :'app') \gexec
SELECT format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO %I', :'mig', :'app') \gexec
SELECT format('ALTER DEFAULT PRIVILEGES FOR ROLE %I IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO %I', :'mig', :'app') \gexec
SQL
}

# grant_owner_only <database> <owner-role> : a store that has exactly one role (directory, identity) owns its schema.
grant_owner_only() {
  GO_DB="$1" GO_OWNER="$2" psql -d "$1" -v ON_ERROR_STOP=1 -qAt <<'SQL'
\getenv owner GO_OWNER
SELECT format('GRANT USAGE, CREATE ON SCHEMA public TO %I', :'owner') \gexec
SQL
}

# ── Ledger (primary shard) ────────────────────────────────────────────────────
ensure_role flowledger_migrator FLOWLEDGER_MIGRATOR_PASSWORD
ensure_role flowledger_app FLOWLEDGER_APP_PASSWORD
# The ledger database normally exists already (the postgres image creates it): never re-own it unless asked.
ensure_database "$LEDGER_DB" flowledger_migrator "${REASSIGN_LEDGER:-false}"
grant_ledger "$LEDGER_DB" flowledger_app flowledger_migrator "${REASSIGN_LEDGER:-false}"

# ── Directory and identity: each its own database and its own role ────────────
ensure_role flowledger_directory FLOWLEDGER_DIRECTORY_PASSWORD
ensure_database "$DIRECTORY_DB" flowledger_directory
grant_owner_only "$DIRECTORY_DB" flowledger_directory

ensure_role flowledger_identity FLOWLEDGER_IDENTITY_PASSWORD
ensure_database "$IDENTITY_DB" flowledger_identity
grant_owner_only "$IDENTITY_DB" flowledger_identity

# ── Optional shards ───────────────────────────────────────────────────────────
for shard in $(echo "${SHARDS:-}" | tr ',' ' '); do
  case "$shard" in
    [a-z]*) ;;
    *) echo "db-init: shard name '$shard' must start with a-z" >&2; exit 1 ;;
  esac
  case "$shard" in
    *[!a-z0-9_-]*) echo "db-init: shard name '$shard' may only use a-z, 0-9, '_' and '-'" >&2; exit 1 ;;
  esac
  [ "${#shard}" -le 32 ] || { echo "db-init: shard name '$shard' is longer than 32 characters" >&2; exit 1; }
  [ "$shard" != primary ] || { echo "db-init: 'primary' is reserved for the ledger database" >&2; exit 1; }

  upper=$(echo "$shard" | tr 'a-z-' 'A-Z_')
  need "SHARD_${upper}_APP_PASSWORD"
  need "SHARD_${upper}_MIGRATOR_PASSWORD"
  shard_db="flowledger_shard_$(echo "$shard" | tr '-' '_')"
  app_role="flowledger_shard_$(echo "$shard" | tr '-' '_')"
  mig_role="flowledger_migrator_shard_$(echo "$shard" | tr '-' '_')"

  ensure_role "$mig_role" "SHARD_${upper}_MIGRATOR_PASSWORD"
  ensure_role "$app_role" "SHARD_${upper}_APP_PASSWORD"
  ensure_database "$shard_db" "$mig_role"
  grant_ledger "$shard_db" "$app_role" "$mig_role"
done

echo "db-init: roles and databases are in place."
