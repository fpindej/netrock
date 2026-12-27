#!/usr/bin/env bash
# Shared setup for offline upgrade rehearsals. Source from a verify script after setting HERE.
set -euo pipefail
umask 077

SCHEMA=''
while [ $# -gt 0 ]; do
    case $1 in
        --schema) SCHEMA=${2:?--schema needs a file}; shift 2 ;;
        -h | --help) sed -n '2,11p' "$0"; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

REPO=$(cd -P "$HERE/../../../.." && pwd -P)
for tool in docker openssl; do
    command -v "$tool" >/dev/null || { echo "$tool not found" >&2; exit 2; }
done
docker info >/dev/null 2>&1 || { echo 'Docker is not running' >&2; exit 2; }

WORK=$(mktemp -d "${TMPDIR:-/tmp}/upgrade-rehearsal.XXXXXX")
CONTAINER=''
cleanup() {
    local rc=$?
    [ -n "$CONTAINER" ] && { docker rm -fv "$CONTAINER" >/dev/null 2>&1 || rc=1; }
    case $WORK in */upgrade-rehearsal.??????) rm -rf -- "$WORK" ;; esac
    exit "$rc"
}
trap cleanup EXIT
trap 'echo "FAIL: line $LINENO" >&2' ERR
trap 'exit 130' INT
trap 'exit 143' TERM

fail() { echo "FAIL: $*" >&2; exit 1; }
step() { printf '\n== %s\n' "$*"; }

if [ -z "$SCHEMA" ]; then
    step 'Produce an upgraded schema with upgrade-verify.sh'
    "$HERE/upgrade-verify.sh" --evidence "$WORK/evidence" >"$WORK/upgrade.log" 2>&1 ||
        { tail -n 40 "$WORK/upgrade.log" >&2; fail 'upgrade-verify.sh'; }
    SCHEMA="$WORK/evidence/schema-upgraded.sql"
fi
[ -f "$SCHEMA" ] || fail "no schema file: $SCHEMA"

step 'Start a disposable PostgreSQL 18 container (no network)'
pg_password=$(openssl rand -hex 24)
CONTAINER=$(POSTGRES_PASSWORD=$pg_password docker run --network none -d -e POSTGRES_PASSWORD \
    --label netrock.upgrade-rehearsal=1 postgres:18)
pg_password=''
for ((i = 0; i < 60; i++)); do
    docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q && break
    sleep 1
done
docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q || fail 'PostgreSQL did not start'
docker exec "$CONTAINER" mkdir /work
for f in legacy-lock-worklist.sql legacy-lock-reconciliation.sql; do
    docker cp "$REPO/src/backend/database/$f" "$CONTAINER:/work/$f" >/dev/null
done
# Setup helpers stop on error; the files under test get no ON_ERROR_STOP from here.
setup() { docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d "$1" "${@:2}"; }
q() { setup "$1" -At -c "$2"; }
fingerprint() {
    setup "$1" -At <<'SQL'
SELECT format('SELECT %L || '' rows='' || count(*) || '' md5='' || coalesce(md5(string_agg(t::text, E''\n'' ORDER BY t::text)), ''-'') FROM %I.%I t',
              schemaname || '.' || tablename, schemaname, tablename)
FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY schemaname, tablename
\gexec
SQL
}
CASE=0
fresh() { CASE=$((CASE + 1)); DB="c$CASE"; q postgres "CREATE DATABASE $DB TEMPLATE base" >/dev/null; }

step 'Load the upgraded schema and populated test fixture'
q postgres 'CREATE DATABASE base' >/dev/null
setup base -f - <"$SCHEMA" >/dev/null
setup base -f - <"$HERE/upgrade-fixture.sql"
