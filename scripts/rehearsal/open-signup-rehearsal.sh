#!/usr/bin/env bash
# Rehearsal of docs/self-hosting/open-signup-rollout.md on a THROWAWAY local stack (issue #307).
#
# What it does: starts one disposable Postgres container (127.0.0.1 only, its own port), seeds demo data through the Simulated provider,
# then walks every stage of the runbook forward and exercises every rollback once, tee-ing a log. Nothing here can reach production:
# every connection string is built from the constants below, inherited FlowLedger/Stripe/connection-string environment variables are
# unset first, and no real credential is ever used (Stripe values are obvious placeholders, no OAuth app is registered, no mail is sent).
#
#   bash scripts/rehearsal/open-signup-rehearsal.sh [--publish-dir DIR] [--stop-after N] [--keep] > rehearsal.log 2>&1
# The script prints a sanitized stream (CR removed, every generated secret replaced by <redacted>): redirect it to produce the log.
#
# Needs: docker, dotnet SDK (to publish the Api once), curl, openssl. The Api is run as Environment=Staging (not Development), so
# auto-migration is off and the runbook's explicit --migrate steps are what is rehearsed.
# Rehearsal-only shortcuts (stated in the log): TenantEncryption:DekCacheTtl and TenantProtection:ShardCacheSeconds are short.
set -u
set -o pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO="$(cd "$HERE/../.." && pwd)"

PUBLISH_DIR=""
STOP_AFTER=99
KEEP=0
while [ $# -gt 0 ]; do
  case "$1" in
    --publish-dir) PUBLISH_DIR="$2"; shift 2 ;;
    --stop-after) STOP_AFTER="$2"; shift 2 ;;
    --keep) KEEP=1; shift ;;
    *) echo "unknown argument $1"; exit 64 ;;
  esac
done

# ---------------------------------------------------------------- isolation constants (the ONLY database the script may touch)
PG_CONTAINER="flrh-pg"
PG_HOST="127.0.0.1"
PG_PORT="55440"
API_PORT="55450"
API_URL="http://127.0.0.1:${API_PORT}"
PG_SUPER_PW="rehearsal-superuser-pw"

# Unset anything inherited that could point the hosts at a real system.
for v in $(compgen -e); do
  case "$v" in
    ConnectionStrings__*|Billing__*|Stripe*|TenantProtection__*|TenantEncryption__*|Signup__*|Auth__*|Api__*|Tenancy__*|Email__*|Secrets__*|Backup__*|Database__*|Setup__*|Mx__*|Quiltt__*|SimpleFin*|Integrations__*|HomeAssistant__*|ObjectStorage__*|ASPNETCORE_*|DOTNET_ENVIRONMENT|Logging__*|Duplicates__*)
      unset "$v" ;;
  esac
done

wpath() { if command -v cygpath >/dev/null 2>&1; then cygpath -m "$1"; else printf '%s' "$1"; fi; }
newguid() { openssl rand -hex 16 | sed -E 's/(.{8})(.{4})(.{4})(.{4})(.{12})/\1-\2-\3-\4-\5/'; }

WORK="$(mktemp -d "${TMPDIR:-/tmp}/flrehearsal.XXXXXX")"
LOG="$WORK/rehearsal.log"
mkdir -p "$WORK/backups" "$WORK/dumps"

# ---------------------------------------------------------------- throwaway secrets (generated per run, redacted from the log)
API_KEY="$(openssl rand -hex 32)"
SIGN_KEY="$(openssl rand -hex 32)"
ADMIN_KEY="$(openssl rand -hex 32)"
KEK_B64="$(openssl rand -base64 32)"
KEK_B64_NEW="$(openssl rand -base64 32)"
DIRKEY_B64="$(openssl rand -base64 32)"
WRONG_KEK_B64="$(openssl rand -base64 32)"
SECRETS=("$API_KEY" "$SIGN_KEY" "$ADMIN_KEY" "$KEK_B64" "$KEK_B64_NEW" "$DIRKEY_B64" "$WRONG_KEK_B64" "$PG_SUPER_PW"
         "rh-owner-pw" "rh-app-pw" "rh-dir-pw" "rh-shardb-owner-pw" "rh-shardb-app-pw")

redact() {
  local sedargs=() s esc
  for s in "${SECRETS[@]}"; do
    esc="$(printf '%s' "$s" | sed -e 's/[][\/.*^$&|]/\\&/g')"
    sedargs+=(-e "s|${esc}|<redacted>|g")
  done
  sed -u "${sedargs[@]}"
}

exec > >(tr -d '\r' | redact | tee "$LOG") 2>&1

H_ID="$(newguid)"          # the household tenant (Api:TenantId); never the well-known constant
ISSUER="https://idp.rehearsal.invalid/application/o/flowledger/"   # the operator's OIDC issuer (rehearsal value)
OWNER_SUB="owner-subject-1"
OWNER_EMAIL="owner@rehearsal.invalid"

# ---------------------------------------------------------------- tiny test framework
PASS=0; FAIL=0
declare -a SUMMARY=()
note()  { echo; echo "### $*"; }
step()  { echo; echo "--- $*"; }
pass()  { PASS=$((PASS+1)); echo "  [PASS] $*"; }
fail()  { FAIL=$((FAIL+1)); echo "  [FAIL] $*"; }
check() { local d="$1"; shift; if "$@" >/dev/null 2>&1; then pass "$d"; else fail "$d"; fi; }
stage_result() { SUMMARY+=("$1|$2|$3|$4"); }

# ---------------------------------------------------------------- docker / SQL helpers (superuser only for provisioning)
conn() { printf 'Host=%s;Port=%s;Database=%s;Username=%s;Password=%s;Maximum Pool Size=8;Include Error Detail=true' "$PG_HOST" "$PG_PORT" "$1" "$2" "$3"; }
assert_rehearsal_conn() { case "$1" in *"Host=$PG_HOST;Port=$PG_PORT;"*) ;; *) echo "REFUSING a connection string that is not the rehearsal server"; exit 99 ;; esac; }
su_sql()  { docker exec -i -e PGPASSWORD="$PG_SUPER_PW" "$PG_CONTAINER" psql -h 127.0.0.1 -U postgres -d "$1" -v ON_ERROR_STOP=1 -At -c "$2"; }
su_file() { docker exec -i -e PGPASSWORD="$PG_SUPER_PW" "$PG_CONTAINER" psql -h 127.0.0.1 -U postgres -d "$1" -v ON_ERROR_STOP=1 -q -f -; }
# role_sql <db> <user> <password> <sql>: run as an application role (so RLS applies to it)
role_sql() { docker exec -i -e PGPASSWORD="$3" "$PG_CONTAINER" psql -h 127.0.0.1 -U "$2" -d "$1" -v ON_ERROR_STOP=1 -At -c "$4"; }
count_as_owner() { role_sql "$1" fl_owner rh-owner-pw "SET app.unscoped='on'; SELECT count(*) FROM $2;" 2>/dev/null | tail -1; }

# ---------------------------------------------------------------- rehearsal configuration (toggles -> environment)
# Runbook keys, exactly as an operator would set them (env var form). Rebuilt by build_env on every start / CLI call.
T_DIR=0; T_ENC=0; T_COL=0; T_COLWRITE=""; T_STRICT=0; T_GUARD=""; T_FPREAD=0; T_FP=0; T_TXT=0; T_TXTWRITE=""
T_RLS=0; T_RUNTIME_USER=owner; T_SHARD=0; T_KEK="$KEK_B64"; T_KEKPREV=""; T_PIN=0; T_SIGNUP=""; T_BILLING=0
T_DIRCONN_SAME=0

build_env() {
  ENVV=()
  local ledger_user ledger_pw
  if [ "$T_RUNTIME_USER" = app ]; then ledger_user=fl_app; ledger_pw=rh-app-pw; else ledger_user=fl_owner; ledger_pw=rh-owner-pw; fi
  local main; main="$(conn fl_ledger "$ledger_user" "$ledger_pw")"
  assert_rehearsal_conn "$main"
  ENVV+=("ASPNETCORE_ENVIRONMENT=Staging" "DOTNET_ENVIRONMENT=Staging" "ASPNETCORE_URLS=$API_URL"
         "Logging__LogLevel__Default=Warning" "Logging__LogLevel__FlowLedger=Information"
         "Api__Key=$API_KEY" "DataAdmin__Key=$ADMIN_KEY" "Api__TenantId=$H_ID" "Secrets__EncryptionKey=$KEK_B64"
         "Backup__Directory=$(wpath "$WORK/backups")" "Backup__DrillAfterBackup=true"
         "Tenancy__LegacyOwnerSubject=$OWNER_SUB" "Tenancy__LegacyOwnerEmail=$OWNER_EMAIL"
         "ConnectionStrings__flowledger=$main"
         "TenantEncryption__DekCacheTtl=00:00:05" "TenantProtection__ShardCacheSeconds=2"
         "Database__MaxPoolSize=8")
  [ "$T_PIN" = 1 ] && ENVV+=("Tenancy__LegacyOwnerIssuer=$ISSUER")
  if [ "$T_RLS" = 1 ] || [ "$T_RUNTIME_USER" = app ]; then
    ENVV+=("ConnectionStrings__flowledger-migrator=$(conn fl_ledger fl_owner rh-owner-pw)")
  fi
  [ "$T_RLS" = 1 ] && ENVV+=("TenantProtection__RowLevelSecurity=true")
  if [ "$T_DIR" = 1 ]; then
    local d; d="$(conn fl_directory fl_dir rh-dir-pw)"; [ "$T_DIRCONN_SAME" = 1 ] && d="$main"
    assert_rehearsal_conn "$d"
    ENVV+=("TenantProtection__Directory=true" "ConnectionStrings__directory=$d" "TenantProtection__DirectoryKey=$DIRKEY_B64")
  fi
  if [ "$T_ENC" = 1 ]; then
    ENVV+=("TenantEncryption__Enabled=true" "TenantEncryption__Kek=$T_KEK")
    [ -n "$T_KEKPREV" ] && ENVV+=("TenantEncryption__KekPrevious=$T_KEKPREV")
  fi
  [ "$T_COL" = 1 ] && ENVV+=("TenantProtection__ColumnEncryption=true")
  [ -n "$T_COLWRITE" ] && ENVV+=("TenantProtection__ColumnEncryptionWrite=$T_COLWRITE")
  [ "$T_STRICT" = 1 ] && ENVV+=("TenantProtection__ColumnEncryptionAllowLegacyPlaintext=false")
  [ -n "$T_GUARD" ] && ENVV+=("TenantProtection__CiphertextGuard=$T_GUARD")
  [ "$T_FPREAD" = 1 ] && ENVV+=("TenantProtection__BlindFingerprintRead=true")
  [ "$T_FP" = 1 ] && ENVV+=("TenantProtection__BlindFingerprint=true")
  [ "$T_TXT" = 1 ] && ENVV+=("TenantProtection__TransactionTextEncryption=true")
  [ -n "$T_TXTWRITE" ] && ENVV+=("TenantProtection__TransactionTextEncryptionWrite=$T_TXTWRITE")
  if [ "$T_SHARD" = 1 ]; then
    local sb_app sb_owner
    sb_app="$(conn fl_shard_b fl_shardb_app rh-shardb-app-pw)"; sb_owner="$(conn fl_shard_b fl_shardb_owner rh-shardb-owner-pw)"
    if [ "$T_RUNTIME_USER" != app ]; then sb_app="$sb_owner"; fi
    assert_rehearsal_conn "$sb_app"
    ENVV+=("TenantProtection__Sharding=true" "ConnectionStrings__flowledger-shard-b=$sb_app" "ConnectionStrings__flowledger-migrator-shard-b=$sb_owner")
  fi
  [ -n "$T_SIGNUP" ] && ENVV+=("Api__TenantSigningKey=$SIGN_KEY" "Signup__Mode=$T_SIGNUP" "Signup__PublicBaseUrl=https://flowledger.rehearsal.invalid" "Signup__AllowedEmails__0=invited@rehearsal.invalid")
  if [ "$T_BILLING" = 1 ]; then
    # Obvious placeholders: the host only validates the SHAPE at start, nothing is sent to Stripe.
    ENVV+=("Billing__Mode=Enabled" "Billing__Stripe__SecretKey=sk_test_REHEARSAL_PLACEHOLDER_ONLY" "Billing__Stripe__WebhookSecret=whsec_REHEARSAL_PLACEHOLDER_ONLY"
           "Billing__Stripe__SuccessUrl=https://flowledger.rehearsal.invalid/account/subscription?ok=1" "Billing__Stripe__CancelUrl=https://flowledger.rehearsal.invalid/account/subscription"
           "Billing__Stripe__PortalReturnUrl=https://flowledger.rehearsal.invalid/account/subscription"
           "Billing__BasePlan__PriceId=price_rehearsal_base" "Billing__AddOns__0__PriceId=price_rehearsal_plus" "Billing__AddOns__1__PriceId=price_rehearsal_pro"
           "Billing__AddOns__2__PriceId=price_rehearsal_max" "Billing__Connectivity__PriceId=price_rehearsal_conn")
  fi
}

DLL=""
DLL_DIR=""
API_PID=""
# cli <args...>: run a one-shot Api command with the current toggles; prints output; the exit code is returned.
cli() {
  build_env
  step "dotnet FlowLedger.Api.dll $*"
  local tmp; tmp="$(mktemp "$WORK/cli.XXXXXX")"
  ( cd "$DLL_DIR" && env "${ENVV[@]}" dotnet FlowLedger.Api.dll "$@" ) >"$tmp" 2>&1
  local rc=$?
  cat "$tmp"; rm -f "$tmp"
  echo "  (exit code $rc)"
  return $rc
}
# expect_exit <code> <description> <args...>
expect_exit() {
  local want="$1" desc="$2"; shift 2
  cli "$@" >"$WORK/last.out" 2>&1; local rc=$?
  cat "$WORK/last.out"
  if [ "$rc" = "$want" ]; then pass "$desc (exit $rc)"; return 0; else fail "$desc (wanted exit $want, got $rc)"; return 1; fi
}

start_api() {
  build_env
  : >"$WORK/api.log"
  ( cd "$DLL_DIR" && exec env "${ENVV[@]}" dotnet FlowLedger.Api.dll ) >"$WORK/api.log" 2>&1 &
  API_PID=$!
  local i
  for i in $(seq 1 60); do
    if curl -fs "$API_URL/alive" >/dev/null 2>&1; then return 0; fi
    if ! kill -0 "$API_PID" 2>/dev/null; then return 1; fi
    sleep 1
  done
  return 1
}
stop_api() {
  if [ -n "$API_PID" ]; then
    kill "$API_PID" 2>/dev/null
    taskkill //F //PID "$API_PID" >/dev/null 2>&1
    wait "$API_PID" 2>/dev/null
    API_PID=""
  fi
  # the dotnet child may outlive the msys wrapper: free the port
  local i
  for i in $(seq 1 20); do curl -fs "$API_URL/alive" >/dev/null 2>&1 || return 0; sleep 1; done
  local p; p="$(netstat -ano 2>/dev/null | tr -d '\r' | awk -v port=":$API_PORT" '$2 ~ port"$" && $4=="LISTENING" {print $5}' | head -1)"
  [ -n "$p" ] && taskkill //F //PID "$p" >/dev/null 2>&1
  sleep 1
}
# api_up <description>: start with current toggles and require it to become healthy
api_up() { if start_api; then pass "$1: host started"; return 0; else fail "$1: host did not start"; tail -n 15 "$WORK/api.log"; return 1; fi; }
# api_refuses <description> [log-pattern]: the host MUST refuse to start (the startup guard / validation is the evidence)
api_refuses() {
  local desc="$1" pat="${2:-}"
  if start_api; then fail "$desc: host started but should have refused"; stop_api; return 1; fi
  sleep 1
  local line; line="$(grep -m1 -iE "${pat:-refus|must|requires|not|fail}" "$WORK/api.log" | cut -c1-300)"
  if [ -n "$pat" ] && ! grep -qiE "$pat" "$WORK/api.log"; then fail "$desc: refused, but the message did not match /$pat/"; tail -n 8 "$WORK/api.log"; return 1; fi
  pass "$desc: host refused to start"
  echo "      message: $line"
  return 0
}

HTTP=""; BODY=""
# api <METHOD> <path> <tenant-id> [json-body]  -> HTTP (status), BODY
api() {
  local method="$1" path="$2" tenant="$3" body="${4:-}"
  local args=(-s -o "$WORK/body.out" -w '%{http_code}' -X "$method" "$API_URL$path" -H "X-Api-Key: $API_KEY" -H "X-Admin-Token: $ADMIN_KEY")
  [ -n "$tenant" ] && args+=(-H "X-Tenant-Id: $tenant")
  [ -n "$body" ] && args+=(-H "Content-Type: application/json" -d "$body")
  HTTP="$(curl "${args[@]}" 2>/dev/null)"; BODY="$(cat "$WORK/body.out" 2>/dev/null)"
}
total_count() { curl -s -D - -o /dev/null "$API_URL/api/transactions?$2" -H "X-Api-Key: $API_KEY" -H "X-Tenant-Id: $1" | tr -d '\r' | grep -i '^x-total-count' | awk '{print $2}'; }
resolve_user() { # <issuer> <subject> <email> <verified>  -> tenant id in $RESOLVED
  api POST /api/users/resolve "" "{\"issuer\":\"$1\",\"subject\":\"$2\",\"email\":\"$3\",\"displayName\":\"$2\",\"emailVerified\":$4}"
  RESOLVED="$(printf '%s' "$BODY" | grep -o '"tenantId":"[^"]*"' | head -1 | cut -d'"' -f4)"
  ISHH="$(printf '%s' "$BODY" | grep -o '"isHousehold":[a-z]*' | head -1 | cut -d: -f2)"
}
seed_tenant() { # <tenant>
  api POST /api/connect "$1"; echo "  connect $1 -> HTTP $HTTP"
  api POST /api/sync "$1"; echo "  sync $1 -> HTTP $HTTP"
}
wait_ready() { local i; for i in $(seq 1 20); do curl -fs "$API_URL/ready" >/dev/null 2>&1 && return 0; sleep 1; done; return 1; }
ready_body() { curl -s "$API_URL/ready" 2>/dev/null | cut -c1-600; }
raw_names() { su_sql fl_ledger "SELECT name FROM accounts WHERE tenant_id='$1' ORDER BY created_at LIMIT 1;" ; }
raw_text() { su_sql fl_ledger "SELECT left(description,6) FROM transactions WHERE tenant_id='$1' ORDER BY created_at LIMIT 1;" ; }
accounts_first_name() { curl -s "$API_URL/api/accounts" -H "X-Api-Key: $API_KEY" -H "X-Tenant-Id: $1" | grep -o '"name":"[^"]*"' | head -1 | cut -d'"' -f4; }
dump_dbs() { # <label>
  docker exec -e PGPASSWORD="$PG_SUPER_PW" "$PG_CONTAINER" sh -c "pg_dump -h 127.0.0.1 -U postgres -Fc fl_ledger > /tmp/$1-ledger.dump && pg_dump -h 127.0.0.1 -U postgres -Fc fl_directory > /tmp/$1-directory.dump && ls -l /tmp/$1-*.dump"
}
maybe_stop() { if [ "$1" -ge "$STOP_AFTER" ]; then note "stopping after stage $1 (--stop-after)"; finish; fi; }

finish() {
  stop_api
  echo; echo "================ SUMMARY ================"
  printf '%-34s | %-12s | %-12s | %s\n' "Stage" "Forward" "Rollback" "Notes"
  local row
  for row in "${SUMMARY[@]}"; do IFS='|' read -r a b c d <<<"$row"; printf '%-34s | %-12s | %-12s | %s\n' "$a" "$b" "$c" "$d"; done
  echo "checks passed: $PASS   failed: $FAIL"
  if [ "$KEEP" = 0 ]; then docker rm -f "$PG_CONTAINER" >/dev/null 2>&1; fi
  sleep 1
  [ "$FAIL" = 0 ] && exit 0 || exit 1
}

# ======================================================================================================================
note "FlowLedger open-signup rehearsal  $(date -u +%Y-%m-%dT%H:%M:%SZ)  (commit $(git -C "$REPO" rev-parse --short HEAD 2>/dev/null))"
echo "Isolation: throwaway container '$PG_CONTAINER' on $PG_HOST:$PG_PORT, Api on $API_URL, work dir is a temp dir. No production system, live key or OAuth app is involved."
echo "Rehearsal-only shortcuts: TenantEncryption:DekCacheTtl=00:00:05, TenantProtection:ShardCacheSeconds=2 (production defaults are 5 min / 30 s)."

if [ -z "$PUBLISH_DIR" ]; then
  PUBLISH_DIR="$WORK/api"
  step "dotnet publish src/FlowLedger.Api -c Release"
  dotnet publish "$REPO/src/FlowLedger.Api" -c Release -o "$(wpath "$PUBLISH_DIR")" >"$WORK/publish.log" 2>&1 || { tail -20 "$WORK/publish.log"; echo "publish failed"; exit 2; }
fi
DLL_DIR="$PUBLISH_DIR"
DLL="$(wpath "$PUBLISH_DIR")/FlowLedger.Api.dll"
[ -f "$DLL" ] || { echo "no FlowLedger.Api.dll at $DLL"; exit 2; }

step "provision the throwaway Postgres"
docker rm -f "$PG_CONTAINER" >/dev/null 2>&1
docker run -d --name "$PG_CONTAINER" -e POSTGRES_PASSWORD="$PG_SUPER_PW" -p "$PG_HOST:$PG_PORT:5432" postgres:17-alpine -c max_connections=200 >/dev/null || { echo "docker run failed"; exit 2; }
for i in $(seq 1 40); do docker exec "$PG_CONTAINER" pg_isready -h 127.0.0.1 -U postgres >/dev/null 2>&1 && break; sleep 1; done
sleep 2
su_file postgres <<'SQL'
CREATE ROLE fl_owner       LOGIN PASSWORD 'rh-owner-pw'        CREATEDB;
CREATE ROLE fl_dir         LOGIN PASSWORD 'rh-dir-pw'          CREATEDB;
CREATE ROLE fl_shardb_owner LOGIN PASSWORD 'rh-shardb-owner-pw' CREATEDB;
CREATE ROLE fl_app         LOGIN PASSWORD 'rh-app-pw'          NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
CREATE ROLE fl_shardb_app  LOGIN PASSWORD 'rh-shardb-app-pw'   NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE;
-- the scheduled restore drill (SnapshotRestoreDrill) needs CREATEDB and the right to SET session_replication_role (PG15+: a parameter grant instead of superuser)
GRANT SET ON PARAMETER session_replication_role TO fl_owner, fl_dir, fl_shardb_owner;
CREATE DATABASE fl_ledger    OWNER fl_owner;
CREATE DATABASE fl_directory OWNER fl_dir;
CREATE DATABASE fl_shard_b   OWNER fl_shardb_owner;
SQL
pass "databases fl_ledger, fl_directory, fl_shard_b and roles created"

# ======================================================================================================================
note "STAGE 0: baseline, backup, duplicate-tenant pre-flight (ledger only, every protection flag off)"
S0F=ok; S0R=ok
expect_exit 0 "--migrate on an empty ledger" --migrate || S0F=FAIL
api_up "baseline host" || S0F=FAIL
resolve_user "$ISSUER" "$OWNER_SUB" "$OWNER_EMAIL" true
[ "$RESOLVED" = "$H_ID" ] && pass "owner login joined the household tenant ($RESOLVED)" || { fail "owner login did not map to the household tenant (got '$RESOLVED')"; S0F=FAIL; }
seed_tenant "$H_ID"
resolve_user "$ISSUER" "mirror-subject-1" "mirror@rehearsal.invalid" true; M_ID="$RESOLVED"
seed_tenant "$M_ID"                       # same Simulated data again = the ADR 0014 "mirror" tenant
resolve_user "$ISSUER" "shard-subject-1" "shard@rehearsal.invalid" true; S_ID="$RESOLVED"
seed_tenant "$S_ID"
resolve_user "$ISSUER" "shred-subject-1" "shred@rehearsal.invalid" true; X_ID="$RESOLVED"
seed_tenant "$X_ID"
echo "tenants: household=$H_ID mirror=$M_ID shard-candidate=$S_ID shred-candidate=$X_ID"
H_TX="$(count_as_owner fl_ledger transactions)"; echo "transactions in ledger: $H_TX"
[ "${H_TX:-0}" -gt 0 ] && pass "demo data seeded" || { fail "no demo data seeded"; S0F=FAIL; }

step "pre-flight: read-only identifying query (the runbook's SQL, executed unmodified)"
su_sql fl_ledger "SELECT 1" >/dev/null
docker exec -i -e PGPASSWORD=rh-owner-pw "$PG_CONTAINER" psql -h 127.0.0.1 -U fl_owner -d fl_ledger -v ON_ERROR_STOP=1 -P pager=off -f - <"$HERE/preflight-duplicate-tenants.sql" && pass "pre-flight query ran (read-only)" || { fail "pre-flight query failed"; S0F=FAIL; }

step "backup + restore drill through the application (POST /api/data/backup-now, scheduled-backup path)"
api POST /api/data/backup-now "$H_ID"; echo "  HTTP $HTTP  $(printf '%s' "$BODY" | cut -c1-300)"
[ "$HTTP" = 200 ] && pass "backup-now (verified snapshot + restore drill) as the owner role" || { fail "backup-now failed ($HTTP)"; S0F=FAIL; }
step "snapshot before offboarding (pg_dump of the ledger)"
dump_dbs pre-offboard >/dev/null 2>&1 && pass "pg_dump taken" || { echo "(directory not created yet: ledger only)"; docker exec -e PGPASSWORD="$PG_SUPER_PW" "$PG_CONTAINER" sh -c "pg_dump -h 127.0.0.1 -U postgres -Fc fl_ledger > /tmp/pre-offboard-ledger.dump && ls -l /tmp/pre-offboard-ledger.dump" && pass "pg_dump of the ledger taken"; }

step "offboard the mirror tenant (operator decision; here the mirror is, by construction, the one to remove)"
api POST "/api/data/tenants/$H_ID/offboard" "$H_ID" "{\"confirmTenantId\":\"$H_ID\"}"; echo "  offboard HOUSEHOLD -> HTTP $HTTP (must be refused)"
[ "$HTTP" = 409 ] && pass "household tenant offboarding refused (409)" || { fail "household offboarding was not refused ($HTTP)"; S0F=FAIL; }
api POST "/api/data/tenants/$M_ID/offboard" "$H_ID" "{\"confirmTenantId\":\"00000000-0000-0000-0000-000000000009\"}"; echo "  wrong confirmTenantId -> HTTP $HTTP"
[ "$HTTP" = 400 ] && pass "mismatched confirmTenantId refused (400)" || { fail "mismatched confirm not refused ($HTTP)"; S0F=FAIL; }
api POST "/api/data/tenants/$M_ID/offboard" "$H_ID" "{\"confirmTenantId\":\"$M_ID\"}"; echo "  offboard mirror -> HTTP $HTTP  $(printf '%s' "$BODY" | cut -c1-200)"
[ "$HTTP" = 200 ] && pass "mirror tenant offboarded" || { fail "offboard failed ($HTTP)"; S0F=FAIL; }
[ "$(count_as_owner fl_ledger "transactions WHERE tenant_id='$M_ID'")" = 0 ] && pass "no transactions left for the offboarded tenant" || { fail "rows remain"; S0F=FAIL; }

step "rollback of stage 0 = restore the pre-offboard snapshot into a scratch database (drill)"
su_sql postgres "CREATE DATABASE fl_ledger_restore OWNER fl_owner;" >/dev/null
docker exec -e PGPASSWORD="$PG_SUPER_PW" "$PG_CONTAINER" sh -c "pg_restore -h 127.0.0.1 -U postgres -d fl_ledger_restore --no-owner --role=fl_owner /tmp/pre-offboard-ledger.dump" >/dev/null 2>&1
RT="$(su_sql fl_ledger_restore "SELECT count(*) FROM transactions WHERE tenant_id='$M_ID'")"
[ "${RT:-0}" -gt 0 ] && pass "restored snapshot still holds the offboarded tenant's $RT rows (offboarding is only reversible from the snapshot)" || { fail "restore drill did not recover the tenant"; S0R=FAIL; }
su_sql postgres "DROP DATABASE fl_ledger_restore;" >/dev/null
stage_result "0 backup + pre-flight + offboard" "$S0F" "$S0R" "offboard is irreversible except from the snapshot"
stop_api
maybe_stop 0

# ======================================================================================================================
note "STAGE 1: escrow keys, tenant directory (ADR 0023 P2)"
S1F=ok; S1R=ok
echo "Escrow (rehearsal): KEK and directory key were generated for this run (never written to the log); the real runbook stores two independent copies BEFORE this step."
T_DIR=1; T_DIRCONN_SAME=1
expect_exit 1 "directory pointed at the ledger database is refused" --directory-populate --dry-run || S1F=FAIL
T_DIRCONN_SAME=0
expect_exit 0 "--migrate creates the directory schema" --migrate || S1F=FAIL
expect_exit 0 "--directory-populate --dry-run" --directory-populate --dry-run || S1F=FAIL
[ "$(su_sql fl_directory "SELECT count(*) FROM information_schema.tables WHERE table_schema='directory' AND table_name='tenants'" 2>/dev/null)" = 1 ] && pass "dry run wrote nothing beyond the schema that --migrate made" || true
[ "$(su_sql fl_directory "SELECT count(*) FROM directory.tenants")" = 0 ] && pass "dry run created no directory rows" || { fail "dry run wrote rows"; S1F=FAIL; }
expect_exit 0 "--directory-populate (real)" --directory-populate || S1F=FAIL
DT="$(su_sql fl_directory "SELECT count(*) FROM directory.tenants")"; DL="$(su_sql fl_directory "SELECT count(*) FROM directory.logins")"
echo "directory: $DT tenants, $DL logins"
[ "$DT" -ge 3 ] && pass "directory holds the ledger's tenants" || { fail "directory tenants=$DT"; S1F=FAIL; }
expect_exit 0 "--directory-populate again is idempotent" --directory-populate || S1F=FAIL
[ "$(su_sql fl_directory "SELECT count(*) FROM directory.tenants")" = "$DT" ] && pass "re-run added nothing" || { fail "re-run changed the directory"; S1F=FAIL; }
api_up "directory on" || S1F=FAIL
H_TX2="$(total_count "$H_ID" "")"; echo "household transactions via API with directory on: $H_TX2"
[ -n "$H_TX2" ] && pass "API serves the household with the directory on" || { fail "API read failed"; S1F=FAIL; }
step "restore-drill coverage of the directory: backup-now now also snapshots and drills the directory database"
api POST /api/data/backup-now "$H_ID"; echo "  HTTP $HTTP $(printf '%s' "$BODY" | cut -c1-300)"
[ "$HTTP" = 200 ] && ls "$WORK/backups/directory" 2>/dev/null | grep -q backup && pass "directory snapshot written under Backup:Directory/directory" || { fail "directory backup missing ($HTTP)"; S1F=FAIL; }
stop_api
step "ROLLBACK 1: TenantProtection:Directory=false (only possible before any DEK exists)"
T_DIR=0
api_up "directory off" && pass "host runs with the directory off; ledger untouched" || S1R=FAIL
[ "$(total_count "$H_ID" "")" = "$H_TX2" ] && pass "same data served" || { fail "data differs after rollback"; S1R=FAIL; }
stop_api
T_DIR=1
stage_result "1 directory + escrow" "$S1F" "$S1R" "one-way after stage 2 (DEKs live in the directory)"
maybe_stop 1

# ======================================================================================================================
note "STAGE 2: TenantEncryption + ColumnEncryption (ADR 0023 P4)"
S2F=ok; S2R=ok
step "pre-backfill backup (ledger + directory) and key escrow check"
dump_dbs pre-stage2 && pass "pre-stage-2 dumps taken" || { fail "dump failed"; S2F=FAIL; }
T_ENC=1; T_COL=1
expect_exit 3 "verify --require-complete BEFORE the backfill reports plaintext (3)" --column-encryption-verify --require-complete || S2F=FAIL
expect_exit 0 "backfill --dry-run" --column-encryption-backfill --dry-run || S2F=FAIL
[ "$(su_sql fl_directory "SELECT count(*) FROM directory.tenant_keys")" = 0 ] && pass "dry run created no key" || { fail "dry run minted a key"; S2F=FAIL; }
expect_exit 0 "pilot: backfill --tenant (shard candidate)" --column-encryption-backfill --tenant "$S_ID" || S2F=FAIL
api_up "pilot (mixed plaintext + ciphertext, legacy reads tolerated)" || S2F=FAIL
[ -n "$(accounts_first_name "$S_ID")" ] && pass "pilot tenant reads fine through the app: '$(accounts_first_name "$S_ID")'" || { fail "pilot tenant read failed"; S2F=FAIL; }
stop_api
expect_exit 0 "backfill (all tenants)" --column-encryption-backfill || S2F=FAIL
expect_exit 0 "verify --require-complete" --column-encryption-verify --require-complete || S2F=FAIL
echo "raw account name in the database now: $(raw_names "$S_ID" | cut -c1-5)..."
raw_names "$S_ID" | grep -q '^e1:' && pass "database holds an e1: envelope" || { fail "no envelope at rest"; S2F=FAIL; }
api_up "all encrypted" || S2F=FAIL
N="$(accounts_first_name "$S_ID")"; [ -n "$N" ] && [ "${N:0:3}" != "e1:" ] && pass "app returns plaintext name '$N'" || { fail "app returned '$N'"; S2F=FAIL; }
stop_api
step "strict reads (ColumnEncryptionAllowLegacyPlaintext=false) after verify reports 0 plaintext"
T_STRICT=1
api_up "strict reads" || S2F=FAIL
N="$(accounts_first_name "$S_ID")"; [ -n "$N" ] && pass "strict reads work: '$N'" || { fail "strict read failed"; S2F=FAIL; }
stop_api
step "negative guards (the host must refuse)"
T_STRICT=1; T_COLWRITE=false
api_refuses "ColumnEncryptionWrite=false together with strict reads" "AllowLegacyPlaintext|legacy" || S2F=FAIL
T_COLWRITE=""; T_STRICT=0
T_COL=0
api_refuses "ciphertext present with ColumnEncryption off (CiphertextGuard=FailClosed)" "ciphertext|envelope|ColumnEncryption" || S2F=FAIL
T_GUARD=Warn
if start_api; then
  pass "CiphertextGuard=Warn: host starts"
  echo "  /ready: $(ready_body)"
  [ "$(ready_body)" = "Degraded" ] && pass "/ready reports Degraded (the protection-state check; HTTP $(curl -s -o /dev/null -w '%{http_code}' "$API_URL/ready"), so alert on the body, not the status)" || { fail "/ready is not Degraded"; S2F=FAIL; }
  grep -q "Protection state inconsistent" "$WORK/api.log" && pass "the finding is logged at Error: $(grep -m1 'Protection state inconsistent' "$WORK/api.log" | cut -c1-200)" || { fail "no protection-state log line"; S2F=FAIL; }
  stop_api
else fail "Warn mode did not start"; S2F=FAIL; fi
T_GUARD=""; T_COL=1

step "ROLLBACK 2: strict off -> Write=false -> decrypt-all -> verify --require-decrypted -> flag off"
T_STRICT=0; T_COLWRITE=false
api_up "ColumnEncryptionWrite=false (reads open envelopes, writes plaintext)" || S2R=FAIL
stop_api
expect_exit 0 "decrypt-all --dry-run" --column-encryption-decrypt-all --dry-run || S2R=FAIL
expect_exit 0 "decrypt-all --tenant (pilot)" --column-encryption-decrypt-all --tenant "$S_ID" || S2R=FAIL
expect_exit 3 "verify --require-decrypted while other tenants still hold ciphertext (3)" --column-encryption-verify --require-decrypted || S2R=FAIL
expect_exit 0 "decrypt-all (all tenants)" --column-encryption-decrypt-all || S2R=FAIL
expect_exit 0 "verify --require-decrypted" --column-encryption-verify --require-decrypted || S2R=FAIL
T_COL=0; T_COLWRITE=""
api_up "ColumnEncryption off after decrypt-all" || S2R=FAIL
raw_names "$S_ID" | grep -q '^e1:' && { fail "envelope still at rest"; S2R=FAIL; } || pass "plaintext at rest again"
stop_api
step "forward again (re-enable and re-backfill), then keep going"
T_COL=1
expect_exit 0 "backfill (second time)" --column-encryption-backfill || S2F=FAIL
expect_exit 0 "verify --require-complete" --column-encryption-verify --require-complete || S2F=FAIL
stage_result "2 column encryption" "$S2F" "$S2R" "strict reads + guards exercised"
maybe_stop 2

# ======================================================================================================================
note "STAGE 3: blind fingerprint (read stage, write stage, backfill) then transaction text encryption (#296)"
S3F=ok; S3R=ok
dump_dbs pre-stage3 && pass "pre-stage-3 dumps taken (the only way back to a clear fingerprint)" || { fail "dump failed"; S3F=FAIL; }
T_FPREAD=1
api_up "BlindFingerprintRead=true (stage 1 of 2, every instance first)" || S3F=FAIL
stop_api
T_FPREAD=1; T_FP=1
api_up "BlindFingerprint=true (stage 2: new rows are written blind)" || S3F=FAIL
stop_api
expect_exit 0 "fingerprint-backfill --dry-run" --fingerprint-backfill --dry-run || S3F=FAIL
expect_exit 3 "fingerprint-verify --require-complete BEFORE the backfill (3)" --fingerprint-verify --require-complete || S3F=FAIL
step "text encryption must be refused while a clear fingerprint remains (the fingerprint holds the description in clear)"
T_TXT=1
expect_exit 1 "column-encryption-backfill refuses with the text group on and clear fingerprints present" --column-encryption-backfill || S3F=FAIL
T_TXT=0
expect_exit 0 "fingerprint-backfill" --fingerprint-backfill || S3F=FAIL
expect_exit 0 "fingerprint-verify --require-complete" --fingerprint-verify --require-complete || S3F=FAIL
su_sql fl_ledger "SELECT left(fingerprint,4) AS prefix, count(*) FROM transactions GROUP BY 1"
step "transaction text encryption: now that no clear fingerprint remains the backfill runs"
T_TXT=1
expect_exit 0 "column-encryption-backfill (adds the text group)" --column-encryption-backfill || S3F=FAIL
expect_exit 0 "column-encryption-verify --require-complete" --column-encryption-verify --require-complete || S3F=FAIL
echo "raw description at rest: $(raw_text "$S_ID")"
raw_text "$S_ID" | grep -q '^e1:' && pass "transaction text is an envelope at rest" || { fail "text not encrypted"; S3F=FAIL; }
api_up "text encrypted" || S3F=FAIL
C_ALL="$(total_count "$S_ID" "")"; C_Q="$(total_count "$S_ID" "search=a")"
echo "S tenant transactions: $C_ALL; with search=a: $C_Q"
[ -n "$C_ALL" ] && pass "list + search work through in-memory decrypt (counts $C_ALL / $C_Q)" || { fail "list failed"; S3F=FAIL; }
stop_api

step "ROLLBACK 3a: text only (Write=false -> decrypt-all --group text -> verify -> text flag off); core columns stay sealed"
T_TXTWRITE=false
api_up "TransactionTextEncryptionWrite=false" || S3R=FAIL
stop_api
expect_exit 0 "decrypt-all --group text" --column-encryption-decrypt-all --group text || S3R=FAIL
expect_exit 0 "verify --require-decrypted --group text" --column-encryption-verify --require-decrypted --group text || S3R=FAIL
T_TXT=0; T_TXTWRITE=""
api_up "text flag off, core still sealed" || S3R=FAIL
raw_text "$S_ID" | grep -q '^e1:' && { fail "text still sealed"; S3R=FAIL; } || pass "text plaintext at rest"
raw_names "$S_ID" | grep -q '^e1:' && pass "core columns still sealed" || { fail "core columns lost their seal"; S3R=FAIL; }
stop_api
step "ROLLBACK 3b: fingerprint stage 2 -> stage 1 is safe; both flags off with blind rows must refuse"
T_FP=0; T_FPREAD=1
api_up "BlindFingerprint=false, Read=true (rolled back one stage)" || S3R=FAIL
stop_api
T_FP=0; T_FPREAD=0
api_refuses "both fingerprint flags off while b1: rows exist" "fingerprint|BlindFingerprintRead" || S3R=FAIL
T_FP=1; T_FPREAD=1
step "ROLLBACK 3c: full fingerprint rollback = restore the pre-stage-3 backup (restore drill into scratch databases)"
su_sql postgres "CREATE DATABASE fl_ledger_r OWNER fl_owner;" >/dev/null; su_sql postgres "CREATE DATABASE fl_directory_r OWNER fl_dir;" >/dev/null
docker exec -e PGPASSWORD="$PG_SUPER_PW" "$PG_CONTAINER" sh -c "pg_restore -h 127.0.0.1 -U postgres -d fl_ledger_r --no-owner --role=fl_owner /tmp/pre-stage3-ledger.dump && pg_restore -h 127.0.0.1 -U postgres -d fl_directory_r --no-owner --role=fl_dir /tmp/pre-stage3-directory.dump" >/dev/null 2>&1
CLEAR="$(su_sql fl_ledger_r "SELECT count(*) FROM transactions WHERE fingerprint NOT LIKE 'b1%'")"; BLIND="$(su_sql fl_ledger "SELECT count(*) FROM transactions WHERE fingerprint LIKE 'b1%'")"
echo "restored copy: $CLEAR clear fingerprints; live ledger: $BLIND blind"
[ "${CLEAR:-0}" -gt 0 ] && pass "restored copy has clear fingerprints again" || { fail "restore did not bring back clear fingerprints"; S3R=FAIL; }
# start the host against the restored databases with the SAME escrowed KEK and directory key (proves escrow + reads)
SAVE_MAIN="$(conn fl_ledger fl_owner rh-owner-pw)"
cat >"$WORK/restored.env" <<EOF
EOF
build_env
ENVV2=()
for e in "${ENVV[@]}"; do
  case "$e" in
    ConnectionStrings__flowledger=*) ENVV2+=("ConnectionStrings__flowledger=$(conn fl_ledger_r fl_owner rh-owner-pw)") ;;
    ConnectionStrings__directory=*) ENVV2+=("ConnectionStrings__directory=$(conn fl_directory_r fl_dir rh-dir-pw)") ;;
    TenantProtection__BlindFingerprint=*|TenantProtection__BlindFingerprintRead=*) ;;
    *) ENVV2+=("$e") ;;
  esac
done
: >"$WORK/api.log"
( cd "$DLL_DIR" && exec env "${ENVV2[@]}" dotnet FlowLedger.Api.dll ) >"$WORK/api.log" 2>&1 &
API_PID=$!
for i in $(seq 1 60); do curl -fs "$API_URL/alive" >/dev/null 2>&1 && break; sleep 1; done
N="$(accounts_first_name "$S_ID")"
[ -n "$N" ] && pass "host on the RESTORED databases reads encrypted data with the escrowed KEK + directory key ('$N')" || { fail "restored host cannot read"; S3R=FAIL; tail -5 "$WORK/api.log"; }
stop_api
step "wrong KEK must not open anything (escrow matters)"
ENVV3=(); for e in "${ENVV2[@]}"; do case "$e" in TenantEncryption__Kek=*) ENVV3+=("TenantEncryption__Kek=$WRONG_KEK_B64") ;; *) ENVV3+=("$e") ;; esac; done
: >"$WORK/api.log"; ( cd "$DLL_DIR" && exec env "${ENVV3[@]}" dotnet FlowLedger.Api.dll ) >"$WORK/api.log" 2>&1 &
API_PID=$!
for i in $(seq 1 60); do curl -fs "$API_URL/alive" >/dev/null 2>&1 && break; kill -0 "$API_PID" 2>/dev/null || break; sleep 1; done
curl -s -o /dev/null -w '  GET /api/accounts with the wrong KEK -> HTTP %{http_code}\n' "$API_URL/api/accounts" -H "X-Api-Key: $API_KEY" -H "X-Tenant-Id: $S_ID"
CODE="$(curl -s -o /dev/null -w '%{http_code}' "$API_URL/api/accounts" -H "X-Api-Key: $API_KEY" -H "X-Tenant-Id: $S_ID")"
[ "$CODE" != 200 ] && pass "wrong KEK cannot read (HTTP $CODE)" || { fail "wrong KEK read data"; S3R=FAIL; }
stop_api
su_sql postgres "DROP DATABASE fl_ledger_r;" >/dev/null; su_sql postgres "DROP DATABASE fl_directory_r;" >/dev/null
T_FP=1; T_FPREAD=1; T_TXT=1; T_TXTWRITE=""
step "forward again: text encryption back on, backfill, verify"
expect_exit 0 "column-encryption-backfill (text group again)" --column-encryption-backfill || S3F=FAIL
expect_exit 0 "column-encryption-verify --require-complete" --column-encryption-verify --require-complete || S3F=FAIL
step "strict reads (all groups verified)"
T_STRICT=1
api_up "strict reads with text encryption" || S3F=FAIL
[ -n "$(total_count "$S_ID" "")" ] && pass "reads fine in strict mode" || { fail "strict read failed"; S3F=FAIL; }
stop_api
stage_result "3 blind fingerprint + text" "$S3F" "$S3R" "fingerprint full rollback = restore a pre-stage-3 backup"
maybe_stop 3

# ======================================================================================================================
note "STAGE 4: row-level security with a NOBYPASSRLS runtime role and a separate migrator role (ADR 0023 P3)"
S4F=ok; S4R=ok
step "roles: the runtime role gets DML only (no DDL); the owner role stays the migrator"
su_file fl_ledger <<'SQL'
GRANT USAGE ON SCHEMA public TO fl_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO fl_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO fl_app;
ALTER DEFAULT PRIVILEGES FOR ROLE fl_owner IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO fl_app;
ALTER DEFAULT PRIVILEGES FOR ROLE fl_owner IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO fl_app;
SQL
[ "$(su_sql postgres "SELECT rolbypassrls OR rolsuper FROM pg_roles WHERE rolname='fl_app'")" = f ] && pass "fl_app is NOSUPERUSER NOBYPASSRLS" || { fail "fl_app can bypass RLS"; S4F=FAIL; }
T_RLS=1
expect_exit 0 "--migrate with RowLevelSecurity=true applies the policies (runtime role not switched yet)" --migrate || S4F=FAIL
POL="$(su_sql fl_ledger "SELECT count(*) FROM pg_policies WHERE policyname='flowledger_tenant_isolation'")"
FORCED="$(su_sql fl_ledger "SELECT count(*) FROM pg_class c JOIN pg_policies p ON p.tablename=c.relname WHERE c.relforcerowsecurity")"
echo "policies: $POL, forced tables: $FORCED"
[ "${POL:-0}" -gt 20 ] && pass "$POL tenant policies installed" || { fail "policies=$POL"; S4F=FAIL; }
step "point ConnectionStrings:flowledger at the runtime role"
T_RUNTIME_USER=app
api_up "runtime role + RLS" || S4F=FAIL
for t in "$H_ID" "$S_ID" "$X_ID"; do
  [ -n "$(accounts_first_name "$t")" ] && pass "tenant $t reads through the app under RLS" || { fail "tenant $t cannot read under RLS"; S4F=FAIL; }
done
[ "$(total_count "$S_ID" "")" = "$C_ALL" ] && pass "same transaction count under RLS ($C_ALL)" || { fail "count differs under RLS"; S4F=FAIL; }
step "what the database itself enforces (as fl_app, bypassing the application)"
echo "no tenant set:      $(role_sql fl_ledger fl_app rh-app-pw "SELECT count(*) FROM transactions")"
echo "tenant S set:       $(role_sql fl_ledger fl_app rh-app-pw "SET app.tenant_id='$S_ID'; SELECT count(*) FROM transactions" | tail -1)"
echo "tenant S, others:   $(role_sql fl_ledger fl_app rh-app-pw "SET app.tenant_id='$S_ID'; SELECT count(*) FROM transactions WHERE tenant_id <> '$S_ID'" | tail -1)"
[ "$(role_sql fl_ledger fl_app rh-app-pw "SELECT count(*) FROM transactions")" = 0 ] && pass "no tenant set: zero rows (fail closed)" || { fail "rows visible without a tenant"; S4F=FAIL; }
[ "$(role_sql fl_ledger fl_app rh-app-pw "SET app.tenant_id='$S_ID'; SELECT count(*) FROM transactions WHERE tenant_id <> '$S_ID'" | tail -1)" = 0 ] && pass "tenant S cannot see another tenant's rows" || { fail "cross-tenant rows visible"; S4F=FAIL; }
role_sql fl_ledger fl_app rh-app-pw "CREATE TABLE should_fail(x int)" >/dev/null 2>&1 && { fail "runtime role can run DDL"; S4F=FAIL; } || pass "runtime role cannot run DDL"
step "monitoring signal: flowledger.rls.unscoped_connections (meter FlowLedger.TenantProtection, tag reason); unscoped contexts log at Information"
grep -ciE "unscoped" "$WORK/api.log" | sed 's/^/  unscoped log lines in this host so far: /'
step "scheduled backup + drill under the runtime role"
api POST /api/data/backup-now "$H_ID"; echo "  HTTP $HTTP $(printf '%s' "$BODY" | cut -c1-260)"
if [ "$HTTP" = 200 ]; then pass "backup-now works as the runtime role"; else
  echo "  (expected: the drill creates a scratch database and sets session_replication_role; the runtime role has neither right)"
  su_sql postgres "ALTER ROLE fl_app CREATEDB; GRANT SET ON PARAMETER session_replication_role TO fl_app;" >/dev/null
  api POST /api/data/backup-now "$H_ID"; echo "  after granting CREATEDB + SET session_replication_role to the runtime role: HTTP $HTTP $(printf '%s' "$BODY" | cut -c1-200)"
  [ "$HTTP" = 200 ] && pass "backup-now + drill work once the runtime role has CREATEDB and SET session_replication_role" || { fail "backup-now still fails under RLS ($HTTP)"; S4F=FAIL; }
fi
stop_api
expect_exit 0 "column-encryption-verify as the runtime role under RLS (CLI uses the unscoped session mode)" --column-encryption-verify --require-complete || S4F=FAIL
expect_exit 0 "--directory-populate --dry-run as the runtime role" --directory-populate --dry-run || S4F=FAIL

step "ROLLBACK 4: point flowledger back at the owner, run the rollback SQL, then the flag off"
T_RUNTIME_USER=owner
docker exec -i -e PGPASSWORD=rh-owner-pw "$PG_CONTAINER" psql -h 127.0.0.1 -U fl_owner -d fl_ledger -v ON_ERROR_STOP=1 -q -f - <"$HERE/rls-rollback.sql" && pass "rollback SQL ran" || { fail "rollback SQL failed"; S4R=FAIL; }
[ "$(su_sql fl_ledger "SELECT count(*) FROM pg_policies WHERE policyname='flowledger_tenant_isolation'")" = 0 ] && pass "no tenant policies left" || { fail "policies remain"; S4R=FAIL; }
[ "$(su_sql fl_ledger "SELECT count(*) FROM pg_class WHERE relforcerowsecurity OR relrowsecurity")" = 0 ] && pass "RLS disabled and not forced on every table" || { fail "RLS still on somewhere"; S4R=FAIL; }
T_RLS=0
api_up "RLS off, owner role" || S4R=FAIL
[ "$(total_count "$S_ID" "")" = "$C_ALL" ] && pass "same data served with RLS off" || { fail "data differs"; S4R=FAIL; }
stop_api
step "forward again: --migrate re-applies the policies (idempotent), runtime role back"
T_RLS=1
expect_exit 0 "--migrate (re-applies policies)" --migrate || S4F=FAIL
T_RUNTIME_USER=app
api_up "RLS on, runtime role (kept for the following stages)" || S4F=FAIL
stop_api
stage_result "4 row-level security" "$S4F" "$S4R" "drill role needs CREATEDB + SET session_replication_role"
maybe_stop 4

# ======================================================================================================================
note "STAGE 5: sharding and --shard-move (ADR 0023 P5) (optional stage)"
S5F=ok; S5R=ok
expect_exit 2 "--shard-move with sharding off exits 2" --shard-move "$S_ID" b --dry-run || S5F=FAIL
T_SHARD=1
step "provision shard b (its own database and its own roles), then --migrate migrates every shard"
expect_exit 0 "--migrate (primary + shard b)" --migrate || S5F=FAIL
su_file fl_shard_b <<'SQL'
GRANT USAGE ON SCHEMA public TO fl_shardb_app;
GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA public TO fl_shardb_app;
GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA public TO fl_shardb_app;
ALTER DEFAULT PRIVILEGES FOR ROLE fl_shardb_owner IN SCHEMA public GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO fl_shardb_app;
ALTER DEFAULT PRIVILEGES FOR ROLE fl_shardb_owner IN SCHEMA public GRANT USAGE, SELECT ON SEQUENCES TO fl_shardb_app;
SQL
[ "$(su_sql fl_shard_b "SELECT count(*) FROM pg_policies WHERE policyname='flowledger_tenant_isolation'")" -gt 20 ] && pass "shard b has the schema and the RLS policies" || { fail "shard b not migrated"; S5F=FAIL; }
api_up "sharding on (everything still on primary)" || S5F=FAIL
wait_ready && pass "/ready is OK with two shards (ready only when EVERY shard is migrated)" || { fail "not ready"; S5F=FAIL; }
BEFORE="$(count_as_owner fl_ledger "transactions WHERE tenant_id='$S_ID'")"
expect_exit 0 "--shard-move --dry-run" --shard-move "$S_ID" b --dry-run || S5F=FAIL
expect_exit 0 "--shard-move $S_ID b" --shard-move "$S_ID" b --fence-wait-seconds 3 || S5F=FAIL
SB="$(role_sql fl_shard_b fl_shardb_owner rh-shardb-owner-pw "SET app.unscoped='on'; SELECT count(*) FROM transactions WHERE tenant_id='$S_ID'" | tail -1)"
SP="$(count_as_owner fl_ledger "transactions WHERE tenant_id='$S_ID'")"
echo "tenant S rows: before=$BEFORE  shard b=$SB  primary=$SP"
[ "$SB" = "$BEFORE" ] && [ "$SP" = 0 ] && pass "rows moved: $SB on shard b, 0 left on primary" || { fail "move incomplete"; S5F=FAIL; }
sleep 3
N="$(accounts_first_name "$S_ID")"; [ -n "$N" ] && pass "tenant S is served from shard b and decrypts ('$N')" || { fail "tenant S unreadable after the move"; S5F=FAIL; }
[ -n "$(accounts_first_name "$H_ID")" ] && pass "household (primary) unaffected" || { fail "household broken"; S5F=FAIL; }
stop_api
step "ROLLBACK 5: move the tenant back, then sharding off"
expect_exit 0 "--shard-move $S_ID primary (move back)" --shard-move "$S_ID" primary --fence-wait-seconds 3 || S5R=FAIL
SB="$(role_sql fl_shard_b fl_shardb_owner rh-shardb-owner-pw "SET app.unscoped='on'; SELECT count(*) FROM transactions WHERE tenant_id='$S_ID'" | tail -1)"
SP="$(count_as_owner fl_ledger "transactions WHERE tenant_id='$S_ID'")"
echo "tenant S rows: shard b=$SB primary=$SP"
[ "$SB" = 0 ] && [ "$SP" = "$BEFORE" ] && pass "tenant S fully back on primary" || { fail "move back incomplete"; S5R=FAIL; }
T_SHARD=0
api_up "sharding off" || S5R=FAIL
[ "$(total_count "$S_ID" "")" = "$C_ALL" ] && pass "tenant S served from primary with sharding off" || { fail "S unreadable with sharding off"; S5R=FAIL; }
stop_api
stage_result "5 sharding + shard-move" "$S5F" "$S5R" "sharding off only after every tenant is back on primary"
maybe_stop 5

# ======================================================================================================================
note "OPERATIONS: key rotation and crypto-shred (ADR 0023 P6), rehearsed before the go-live stages so they run on the final protection state"
SKF=ok; SKR=ok
step "KEK rotation: new KEK as TenantEncryption:Kek, old as KekPrevious"
T_KEK="$KEK_B64_NEW"; T_KEKPREV="$KEK_B64"
expect_exit 0 "--key-rotate-kek --dry-run" --key-rotate-kek --dry-run || SKF=FAIL
expect_exit 0 "--key-rotate-kek" --key-rotate-kek || SKF=FAIL
expect_exit 0 "--key-rotate-kek again is idempotent" --key-rotate-kek || SKF=FAIL
T_KEKPREV=""
api_up "host holds ONLY the new KEK" || SKF=FAIL
[ -n "$(accounts_first_name "$S_ID")" ] && pass "everything reads with only the new KEK" || { fail "unreadable with the new KEK only"; SKF=FAIL; }
stop_api
step "ROLLBACK 9a: rotate back (old KEK is the current one, the new becomes previous)"
T_KEK="$KEK_B64"; T_KEKPREV="$KEK_B64_NEW"
expect_exit 0 "--key-rotate-kek (back to the original KEK)" --key-rotate-kek || SKR=FAIL
T_KEKPREV=""
step "DEK rotation for one tenant"
expect_exit 0 "--key-rotate-dek --dry-run" --key-rotate-dek "$S_ID" --dry-run || SKF=FAIL
cli --key-rotate-dek "$S_ID"; RC=$?
if [ "$RC" = 0 ] || [ "$RC" = 3 ]; then pass "--key-rotate-dek (exit $RC; 3 only means envelopes remain until the DEK cache lapses)"; else fail "--key-rotate-dek exit $RC"; SKF=FAIL; fi
sleep 7
expect_exit 0 "--key-rotate-dek --resume after DekCacheTtl" --key-rotate-dek "$S_ID" --resume || SKF=FAIL
echo "raw name at rest: $(raw_names "$S_ID" | cut -c1-5)..."
raw_names "$S_ID" | grep -q '^e1:2:' && pass "envelopes are on DEK version 2" || { fail "not on version 2"; SKF=FAIL; }
api_up "after DEK rotation" || SKF=FAIL
[ -n "$(accounts_first_name "$S_ID")" ] && pass "tenant S still reads" || { fail "unreadable after DEK rotation"; SKF=FAIL; }
stop_api
step "crypto-shred (irreversible): household refused, throwaway tenant shredded after the token round trip"
cli --tenant-crypto-shred "$X_ID" >"$WORK/shred1.out" 2>&1; RC=$?; cat "$WORK/shred1.out"
[ "$RC" = 4 ] && pass "no --confirm: nothing changed, exit 4" || { fail "expected exit 4, got $RC"; SKF=FAIL; }
TOKEN="$(grep -o 'shred-[0-9a-f]*' "$WORK/shred1.out" | head -1)"
expect_exit 4 "a wrong token changes nothing (exit 4, token reprinted)" --tenant-crypto-shred "$X_ID" --confirm "shred-000000000000" || SKF=FAIL
cli --tenant-crypto-shred "$H_ID" --confirm "shred-$(printf '%s' "$H_ID" | tr -d - | cut -c1-12)" >"$WORK/shred2.out" 2>&1; RC=$?; cat "$WORK/shred2.out"
[ "$RC" != 0 ] && pass "household tenant cannot be shredded (exit $RC)" || { fail "household shred ran"; SKF=FAIL; }
XK="$(su_sql fl_directory "SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id='$X_ID'" 2>/dev/null)"; echo "DEK rows for the throwaway tenant before: ${XK:-?}"
expect_exit 0 "--tenant-crypto-shred --confirm $TOKEN" --tenant-crypto-shred "$X_ID" --confirm "$TOKEN" || SKF=FAIL
[ "$(count_as_owner fl_ledger "transactions WHERE tenant_id='$X_ID'")" = 0 ] && pass "tenant rows erased" || { fail "rows remain after shred"; SKF=FAIL; }
[ "$(su_sql fl_directory "SELECT count(*) FROM directory.tenant_keys WHERE ledger_tenant_id='$X_ID'")" = 0 ] && pass "its DEKs are destroyed" || { fail "DEKs remain"; SKF=FAIL; }
SKR_NOTE="rollback of a shred = none by design; restore needs the keys, which are gone"
stage_result "ops key rotation + crypto-shred" "$SKF" "$SKR" "$SKR_NOTE"
maybe_stop 9

# ======================================================================================================================
note "STAGE 6: operator setup wizard (API side; provider consoles are operator-only)"
S6F=ok
T_RUNTIME_USER=app; T_RLS=1
api_up "wizard host" || S6F=FAIL
api GET /api/setup "$H_ID"; echo "  GET /api/setup (household) -> HTTP $HTTP"
[ "$HTTP" = 200 ] && pass "setup wizard reachable by the household tenant" || { fail "setup GET $HTTP"; S6F=FAIL; }
api GET /api/setup "$S_ID"; echo "  GET /api/setup (another tenant) -> HTTP $HTTP"
[ "$HTTP" = 403 ] && pass "another tenant gets 403" || { fail "non-household got $HTTP"; S6F=FAIL; }
api PUT /api/setup/mode "$H_ID" '{"signupMode":"Open","billingMode":"Enabled"}'; echo "  PUT /api/setup/mode Open+Enabled with nothing verified -> HTTP $HTTP $(printf '%s' "$BODY" | cut -c1-300)"
[ "$HTTP" -ge 400 ] && [ "$HTTP" -lt 500 ] && pass "the readiness gate refuses Open/Enabled until the prerequisites are verified (HTTP $HTTP)" || { fail "gate did not refuse ($HTTP)"; S6F=FAIL; }
stop_api
stage_result "6 setup wizard (API side)" "$S6F" "n/a" "SMTP/Turnstile/OAuth/Stripe verification is operator-only (needs real accounts)"
maybe_stop 6

# ======================================================================================================================
note "STAGE 7 (pin Tenancy:LegacyOwnerIssuer, a precondition of sign-up), STAGE 8 (Signup:Mode Invite -> Open), STAGE 9 (billing)"
S7F=ok; S7R=ok; S8F=ok; S8R=ok; S9F=ok; S9R=ok
T_PIN=0
api_up "UNPINNED (issuer blank)" || S7F=FAIL
resolve_user "google" "attacker-google-subject-1" "$OWNER_EMAIL" true
echo "  a Google login with the owner's verified email, issuer NOT pinned -> tenant $RESOLVED isHousehold=$ISHH"
[ "$ISHH" = true ] && pass "DEMONSTRATED: without the pin that login joins the household tenant (this is why the pin must come first)" || { fail "expected the unpinned takeover to be demonstrable"; S7F=FAIL; }
stop_api
T_PIN=1
api_up "PINNED (Tenancy:LegacyOwnerIssuer=the IdP issuer)" || S7F=FAIL
resolve_user "google" "attacker-google-subject-2" "$OWNER_EMAIL" true
echo "  same email via Google, issuer pinned -> tenant $RESOLVED isHousehold=$ISHH"
[ "$ISHH" = false ] && [ "$RESOLVED" != "$H_ID" ] && pass "pinned: the Google login gets its own tenant, not the household" || { fail "pin did not stop the takeover"; S7F=FAIL; }
resolve_user "$ISSUER" "$OWNER_SUB" "$OWNER_EMAIL" true
[ "$ISHH" = true ] && pass "the owner's real IdP login still maps to the household" || { fail "owner lost the household"; S7F=FAIL; }
stop_api
step "ROLLBACK 7: unset the pin (it only narrows who adopts the household; nothing is stored)"
T_PIN=0; api_up "pin removed" && pass "host starts without the pin (safe only while sign-up is Closed)" || S7R=FAIL
stop_api
T_PIN=1

step "STAGE 8a: Signup:Mode=Invite"
T_SIGNUP=Invite
api_up "Signup:Mode=Invite" || S8F=FAIL
resolve_user "google" "stranger-1" "stranger@elsewhere.invalid" true
[ "$HTTP" = 403 ] && pass "uninvited verified email: 403 (no tenant)" || { fail "uninvited email got $HTTP"; S8F=FAIL; }
resolve_user "google" "invited-1" "invited@rehearsal.invalid" false
[ "$HTTP" = 403 ] && pass "invited address but UNVERIFIED email: 403" || { fail "unverified invite got $HTTP"; S8F=FAIL; }
resolve_user "google" "invited-2" "invited@rehearsal.invalid" true
[ "$HTTP" = 200 ] && [ "$ISHH" = false ] && pass "invited + verified: own tenant $RESOLVED" || { fail "invited login got $HTTP"; S8F=FAIL; }
stop_api
step "STAGE 8b: Signup:Mode=Open"
T_SIGNUP=Open
api_up "Signup:Mode=Open" || S8F=FAIL
resolve_user "google" "stranger-2" "stranger2@elsewhere.invalid" true
[ "$HTTP" = 200 ] && [ "$ISHH" = false ] && pass "Open: any verified login gets its own tenant" || { fail "Open refused ($HTTP)"; S8F=FAIL; }
stop_api
step "ROLLBACK 8: back to Invite, then Closed (unset)"
T_SIGNUP=Invite; api_up "back to Invite" || S8R=FAIL
resolve_user "google" "stranger-3" "stranger3@elsewhere.invalid" true
[ "$HTTP" = 403 ] && pass "Invite again refuses strangers" || { fail "Invite rollback ineffective ($HTTP)"; S8R=FAIL; }
stop_api
T_SIGNUP=""; api_up "Signup:Mode unset (Closed)" || S8R=FAIL
stop_api

step "STAGE 9: Billing:Mode=Enabled on the API (Stripe TEST PLACEHOLDERS: shape-validated at start only, nothing is sent to Stripe)"
echo "TODO(#309): re-check key names once the Billing configuration PR lands (Billing:Packages[], AutomaticTax, AccrualMode); this rehearsal used the keys on master at the time."
T_BILLING=1
api_up "Billing:Mode=Enabled (placeholders)" || S9F=FAIL
api GET /api/billing/status "$H_ID"; echo "  GET /api/billing/status -> HTTP $HTTP $(printf '%s' "$BODY" | cut -c1-160)"
[ "$HTTP" = 200 ] && pass "billing routes are mapped when Enabled" || { fail "billing status $HTTP"; S9F=FAIL; }
stop_api
T_BILLING=0
api_up "Billing:Mode=Disabled (rollback)" || S9R=FAIL
api GET /api/billing/status "$H_ID"
[ "$HTTP" = 404 ] && pass "billing routes gone again (404): every feature on, nothing stored or called" || { fail "billing still mapped ($HTTP)"; S9R=FAIL; }
stop_api
step "Billing:Mode=Enabled without the directory must refuse to start"
T_BILLING=1; T_DIR=0
api_refuses "Billing Enabled with TenantProtection:Directory=false" "directory" || S9F=FAIL
T_DIR=1; T_BILLING=0
stage_result "7 pin Tenancy:LegacyOwnerIssuer" "$S7F" "$S7R" "takeover without the pin demonstrated"
stage_result "8 Signup Invite -> Open (API side)" "$S8F" "$S8R" "web host, SMTP, Turnstile, OAuth apps are operator-only; needs Api:TenantSigningKey"
stage_result "9 billing (API side, placeholders)" "$S9F" "$S9R" "keys on master; TODO re-check after #309; Stripe/Web are operator-only"

finish
