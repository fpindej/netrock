#!/usr/bin/env bash
# Template repo only. Rehearses src/backend/database/owner-transfer.sql (working tree copy) on a populated,
# postgres-owned database initialized from a released tag, then runs the candidate's real --prepare-database twice
# as the new owner. Independent of upgrade-verify.sh, which restores its owner rehearsal with --no-owner and so never
# moves objects that postgres created.
#
#   .claude/skills/init-verify/scripts/owner-transfer-verify.sh [--from <tag>] [--to <ref>]
#
# --from  released tag the application was initialized from (default v2.6.3)
# --to    committed candidate (default HEAD) that provides --prepare-database and the upgrade migration
#
# Steps: export and initialize both refs in a private temp dir, generate the old Initial SQL and the upgrade
# migration, build the candidate. In a disposable PostgreSQL 18 container without network: the old Initial, the
# upgrade fixture and the release's Hangfire schema, all owned by postgres, plus unrelated postgres objects in the
# same database and a second database. Then every refusal, a client connecting during the transfer, the review
# report, the dry run, the CLI refusing the untransferred database, apply, repeat, the printed undo, re-apply, the CLI
# twice with the runtime's directory, audit and empty read-only installation checks, and a restore of the
# pre-transfer backup.
# Exit 0 means every check passed. Boundaries as in upgrade-verify.sh: no published port, no host database URL,
# no change to the source checkout, git config or user secrets.
set -euo pipefail
umask 077
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_COMMON_DIR GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES

FROM=v2.6.3
TO=HEAD
NAME=UpgradeCheck
while [ $# -gt 0 ]; do
    case $1 in
        --from) FROM=${2:?--from needs a tag}; shift 2 ;;
        --to) TO=${2:?--to needs a ref}; shift 2 ;;
        -h | --help) sed -n '2,20p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done

HERE=$(cd -P "$(dirname "$0")" && pwd -P)
REPO=$(git -C "$HERE" rev-parse --show-toplevel)
TRANSFER="$REPO/src/backend/database/owner-transfer.sql"
FROM_SHA=$(git -C "$REPO" rev-parse --verify -q --end-of-options "$FROM^{commit}") || { echo "Unknown ref: $FROM" >&2; exit 2; }
TO_SHA=$(git -C "$REPO" rev-parse --verify -q --end-of-options "$TO^{commit}") || { echo "Unknown ref: $TO" >&2; exit 2; }
for tool in docker dotnet git tar lsof openssl; do
    command -v "$tool" >/dev/null || { echo "$tool not found" >&2; exit 2; }
done
docker info >/dev/null 2>&1 || { echo 'Docker is not running' >&2; exit 2; }
[ -f "$TRANSFER" ] || { echo "missing $TRANSFER" >&2; exit 2; }

WORK=$(mktemp -d "${TMPDIR:-/tmp}/owner-transfer-verify.XXXXXX")
WORK=$(cd -P "$WORK" && pwd -P)
CONTAINER=''
VOLUMES=()
RUN_ID=$(openssl rand -hex 16)
LOG="$WORK/step.log"
# Cleanup reports through saved descriptors: an EXIT trap inherits the redirections of a failing function.
exec 3>&1 4>&2
cleanup() {
    local rc=$? left=() id
    set +e
    exec 1>&3 2>&4
    docker ps -aq --no-trunc --filter "label=netrock.owner-transfer-run=$RUN_ID" | while read -r id; do
        docker rm -fv "$id" >/dev/null 2>&1
    done
    case $WORK in */owner-transfer-verify.??????) rm -rf -- "$WORK" ;; esac
    [ -e "$WORK" ] && left+=("$WORK")
    [ -n "$(docker ps -aq --filter "label=netrock.owner-transfer-run=$RUN_ID")" ] && left+=(containers)
    for id in ${VOLUMES[@]+"${VOLUMES[@]}"}; do docker volume inspect "$id" >/dev/null 2>&1 && left+=("volume $id"); done
    if [ ${#left[@]} -gt 0 ]; then echo "CLEANUP INCOMPLETE: ${left[*]}" >&2; rc=1; else echo 'cleanup: verified gone: temp dir, containers, volumes'; fi
    exit "$rc"
}
trap cleanup EXIT
set -E
trap 'echo "FAIL: line $LINENO" >&4' ERR
trap 'exit 130' INT
trap 'exit 143' TERM

mkdir "$WORK/tmp" "$WORK/appdata" "$WORK/home"
printf '[user]\n\tname = Owner Transfer Verify\n\temail = owner-transfer-verify@example.invalid\n[commit]\n\tgpgsign = false\n[init]\n\tdefaultBranch = main\n' >"$WORK/gitconfig"
export GIT_CONFIG_GLOBAL="$WORK/gitconfig" GIT_CONFIG_NOSYSTEM=1 APPDATA="$WORK/appdata" TMPDIR="$WORK/tmp"

step() { printf '\n== %s\n' "$*"; }
fail() { echo "FAIL: $*" >&2; exit 1; }
run() { "$@" >"$LOG" 2>&1 || { tail -n 40 "$LOG" >&2; fail "$*"; }; }
isolated() {
    env -i PATH="$PATH" HOME="$WORK/home" TMPDIR="$TMPDIR" APPDATA="$APPDATA" \
        GIT_CONFIG_GLOBAL="$GIT_CONFIG_GLOBAL" GIT_CONFIG_NOSYSTEM=1 \
        NUGET_PACKAGES="${NUGET_PACKAGES:-$HOME/.nuget/packages}" \
        MSBUILDDISABLENODEREUSE=1 DOTNET_CLI_USE_MSBUILD_SERVER=0 UseSharedCompilation=false \
        DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NO_COLOR=1 "$@"
}
ef() {
    isolated dotnet ef "$@" --project "src/backend/$NAME.Infrastructure" --startup-project "src/backend/$NAME.WebApi" \
        --configuration Release
}
free_base() {
    local base=23000 p busy
    while [ "$base" -le 60000 ]; do
        busy=0
        for ((p = base; p <= base + 10; p++)); do
            lsof -nP -iTCP:"$p" -sTCP:LISTEN >/dev/null 2>&1 && { busy=1; break; }
        done
        [ "$busy" = 0 ] && { echo "$base"; return 0; }
        base=$((base + 20))
    done
    return 1
}
init_export() {
    local dir=$2 port
    mkdir "$dir"
    git -C "$REPO" archive --format=tar "$1" | tar -x -C "$dir"
    (cd "$dir" && isolated git init -q && isolated git add -A && isolated git commit -qm "export $1")
    port=$(free_base) || fail 'no free port range for init preflight'
    (cd "$dir" && run isolated NETROCK_INIT_PASSWORD="Ot1-$(openssl rand -hex 24)" ./init.sh --name "$NAME" --port "$port" \
        --email owner-transfer-verify@example.test --yes --no-build --no-commit --no-aspire)
}

# --- Exports ---------------------------------------------------------------------------------

OLD="$WORK/old"
NEW="$WORK/new"
MIGRATIONS="src/backend/$NAME.Infrastructure/Persistence/Migrations"
step "Export and initialize $FROM (${FROM_SHA:0:9}) and $TO (${TO_SHA:0:9}) as $NAME"
init_export "$FROM_SHA" "$OLD"
init_export "$TO_SHA" "$NEW"
(cd "$OLD" && run ef migrations script -o "$WORK/old-initial.sql")
initial=("$OLD/$MIGRATIONS"/*_Initial.cs)
[ ${#initial[@]} = 1 ] && [ -f "${initial[0]}" ] || fail "expected one Initial migration in the $FROM export"
OLD_INITIAL=$(basename "${initial[0]}" .cs)
rm -rf "${NEW:?}/$MIGRATIONS"
cp -R "$OLD/$MIGRATIONS" "$NEW/$MIGRATIONS"
(cd "$NEW" && run ef migrations add Upgrade --output-dir Persistence/Migrations)
(cd "$NEW" && run isolated dotnet build "src/backend/$NAME.WebApi" -c Release --no-restore -o "$WORK/owner")
UPGRADE=$(basename "$(ls "$NEW/$MIGRATIONS"/*_Upgrade.cs)" .cs)
echo "ok: $OLD_INITIAL plus $UPGRADE, candidate built"

# --- Database --------------------------------------------------------------------------------

step 'Start a disposable PostgreSQL 18 container (no network)'
CONTAINER=$(POSTGRES_PASSWORD=$(openssl rand -hex 24) docker run --network none -d -e POSTGRES_PASSWORD \
    --label netrock.owner-transfer-verify=1 --label "netrock.owner-transfer-run=$RUN_ID" postgres:18)
read -r -a VOLUMES <<<"$(docker inspect -f '{{range .Mounts}}{{.Name}} {{end}}' "$CONTAINER")"
for ((i = 0; i < 60; i++)); do docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q && break; sleep 1; done
docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q || fail 'PostgreSQL did not start'
docker exec "$CONTAINER" mkdir /work
docker cp "$TRANSFER" "$CONTAINER:/work/owner-transfer.sql" >/dev/null

psql_as() { docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U "$1" -d "$2" "${@:3}"; }
q() { psql_as postgres "$1" -At -c "$2"; }
apply_sql() { LC_ALL=C sed $'1s/^\xef\xbb\xbf//' "$2" | psql_as postgres "$1" >"$LOG" 2>&1 || { tail -n 40 "$LOG" >&2; fail "apply $2"; }; }
# Every non-system object with its owner, in both databases: db|kind|schema|name|owner.
inventory() {
    local db
    for db in app other; do
        q "$db" "SELECT d.datname || '|database||' || d.datname || '|' || pg_get_userbyid(d.datdba) FROM pg_database d WHERE d.datname = current_database()
            UNION ALL SELECT current_database() || '|schema||' || nspname || '|' || pg_get_userbyid(nspowner) FROM pg_namespace
            WHERE nspname <> 'information_schema' AND nspname !~ '^pg_'
            UNION ALL SELECT current_database() || '|rel' || c.relkind::text || '|' || n.nspname || '|' || c.relname || '|' || pg_get_userbyid(c.relowner)
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            UNION ALL SELECT current_database() || '|function|' || n.nspname || '|' || p.proname || '|' || pg_get_userbyid(p.proowner)
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            UNION ALL SELECT current_database() || '|type|' || n.nspname || '|' || t.typname || '|' || pg_get_userbyid(t.typowner)
            FROM pg_type t JOIN pg_namespace n ON n.oid = t.typnamespace WHERE n.nspname <> 'information_schema' AND n.nspname !~ '^pg_'
            ORDER BY 1"
    done
}
fingerprint() {
    psql_as postgres "$1" -At <<'SQL'
SELECT format('SELECT %L || '' rows='' || count(*) || '' md5='' || coalesce(md5(string_agg(t::text, E''\n'' ORDER BY t::text)), ''-'') FROM %I.%I t',
              schemaname || '.' || tablename, schemaname, tablename)
FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema') ORDER BY schemaname, tablename
\gexec
SQL
}
history() { q "$1" 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1' | paste -sd' ' -; }
# transfer <db> [psql -v args...]: as postgres unless RUN_AS is set; without ON_ERROR_STOP from the caller.
transfer() {
    RC=0
    docker exec -i "$CONTAINER" psql -X -q -U "${RUN_AS:-postgres}" -d "$1" "${@:2}" -f /work/owner-transfer.sql \
        >"$WORK/out" 2>&1 || RC=$?
}
VARS=(-v database=app -v owner=app_owner -v runtime=app_runtime)
rejects() {
    local label=$1 db=$2 expect=$3 before
    before=$(inventory)
    transfer "$db" "${@:4}"
    [ "$RC" != 0 ] || { cat "$WORK/out" >&2; fail "$label: accepted"; }
    grep -qF -- "$expect" "$WORK/out" || { cat "$WORK/out" >&2; fail "$label: expected '$expect'"; }
    [ "$(inventory)" = "$before" ] || fail "$label: ownership changed"
    echo "ok: rejects $label (exit $RC, unchanged)"
}
owner_password=$(openssl rand -hex 24)
prepare() {
    ConnectionStrings__Database="Host=127.0.0.1;Database=$1;Username=app_owner;Password=$owner_password" \
        docker run --rm --ulimit core=0 --network "container:$CONTAINER" --label "netrock.owner-transfer-run=$RUN_ID" \
        --user "$(id -u):$(id -g)" --cap-drop ALL --security-opt no-new-privileges \
        -e ConnectionStrings__Database -e DatabasePreparation__RuntimeRole=app_runtime \
        -e JobScheduling__Enabled=true -e DOTNET_ENVIRONMENT=Production \
        -v "$WORK/owner:/probe:ro" -w /probe mcr.microsoft.com/dotnet/aspnet:10.0 \
        dotnet "$NAME.WebApi.dll" --prepare-database >"$LOG" 2>&1
}

step 'Provision the owner and runtime logins (explicit, outside the transfer script)'
OWNER_PASSWORD=$owner_password RUNTIME_PASSWORD=$(openssl rand -hex 24) \
    docker exec -i -e OWNER_PASSWORD -e RUNTIME_PASSWORD "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres <<'SQL'
\getenv owner_password OWNER_PASSWORD
\getenv runtime_password RUNTIME_PASSWORD
CREATE ROLE app_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'owner_password';
CREATE ROLE app_runtime LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS PASSWORD :'runtime_password';
SQL

step "Populated $FROM database owned by postgres, with the release's Hangfire schema"
q postgres 'CREATE DATABASE app' >/dev/null
apply_sql app "$WORK/old-initial.sql"
apply_sql app "$HERE/upgrade-fixture.sql"
# v2.6.3 installed Hangfire as postgres at startup. The pinned Hangfire.PostgreSql is unchanged, so install it with
# the candidate into a scratch database and copy the result into app without owners or grants.
git -C "$REPO" diff --quiet "$FROM_SHA" "$TO_SHA" -- src/backend/Directory.Packages.props ||
    ! git -C "$REPO" diff "$FROM_SHA" "$TO_SHA" -- src/backend/Directory.Packages.props | grep -q 'Hangfire.PostgreSql' ||
    fail "Hangfire.PostgreSql changed between $FROM and $TO; install the release's schema another way"
q postgres 'CREATE DATABASE scratch OWNER app_owner' >/dev/null
prepare scratch || { tail -n 20 "$LOG" >&2; fail 'scratch Hangfire install'; }
# The release's Initial migration already creates the schema and its EF tables (pausedjobs): copy only the rest.
[ "$(q app "SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname = 'hangfire'")" = postgres ] ||
    fail "expected the $FROM Initial to create a postgres-owned hangfire schema"
EF_JOB_TABLES=$(q app "SELECT string_agg('-T hangfire.' || tablename, ' ') FROM pg_tables WHERE schemaname = 'hangfire' AND tablename ~ '^[a-z_]+$'")
docker exec -e EF_JOB_TABLES="$EF_JOB_TABLES" "$CONTAINER" sh -c 'pg_dump -U postgres -d scratch -n hangfire $EF_JOB_TABLES --no-owner --no-privileges |
    grep -vx "CREATE SCHEMA hangfire;" | psql -X -q -v ON_ERROR_STOP=1 -U postgres -d app' >"$LOG" 2>&1 ||
    { tail -n 20 "$LOG" >&2; fail 'copy Hangfire schema'; }
q postgres 'DROP DATABASE scratch' >/dev/null
q app "SELECT 'hangfire tables: ' || count(*) FROM pg_tables WHERE schemaname = 'hangfire'"
# Unrelated postgres objects that must not move: in app's public and another schema, and in a second database.
psql_as postgres app <<'SQL'
CREATE TABLE public.operator_notes (id int GENERATED ALWAYS AS IDENTITY PRIMARY KEY, note text);
CREATE FUNCTION public.operator_noop() RETURNS int LANGUAGE sql AS 'SELECT 1';
CREATE SCHEMA reporting;
CREATE TABLE reporting.snapshots (id bigserial PRIMARY KEY);
CREATE VIEW reporting.user_count AS SELECT count(*) AS n FROM auth."Users";
SQL
q postgres 'CREATE DATABASE other' >/dev/null
psql_as postgres other -c 'CREATE SCHEMA auth; CREATE TABLE auth."Users" (id int PRIMARY KEY);'
R="$WORK/results"
mkdir "$R"
inventory >"$R/before.txt"
fingerprint app >"$R/data-before.txt"
grep -c '^app|' "$R/before.txt" | sed 's/^/objects in app: /'
grep -q '^app|.*|postgres$' "$R/before.txt" || fail 'nothing owned by postgres'

step 'The candidate CLI refuses the untransferred database'
before=$(inventory)
if prepare app; then fail '--prepare-database accepted a postgres-owned database'; fi
grep -q 'must be owned by the owner role' "$LOG" || { tail -n 20 "$LOG" >&2; fail 'unexpected CLI refusal'; }
[ "$(inventory)" = "$before" ] && [ "$(history app)" = "$OLD_INITIAL" ] || fail 'refused CLI changed the database'
echo 'ok: refused with ownership problems, nothing changed'

step 'Refusals leave ownership unchanged'
q postgres 'CREATE ROLE super_owner LOGIN SUPERUSER; CREATE ROLE member_owner LOGIN IN ROLE postgres; CREATE ROLE intruder NOLOGIN' >/dev/null
rejects 'missing database' app 'set database to the name of the database'
rejects 'wrong database' app 'set database to the name of the database' -v database=other -v owner=app_owner -v runtime=app_runtime
rejects 'invalid apply' app 'apply must be on or off' "${VARS[@]}" -v apply=yes
rejects 'missing owner' app 'the owner role does not exist' -v database=app -v owner=nobody -v runtime=app_runtime
rejects 'superuser owner' app 'must be a login and not a superuser' -v database=app -v owner=super_owner -v runtime=app_runtime
rejects 'owner as runtime' app 'three different roles' -v database=app -v owner=app_owner -v runtime=app_owner
rejects 'missing runtime' app 'the runtime role does not exist' -v database=app -v owner=app_owner -v runtime=nobody
rejects 'owner member of postgres' app 'the owner role must not be a member of postgres' -v database=app -v owner=member_owner -v runtime=app_runtime
rejects 'non-login owner' app 'the owner role must be a login' -v database=app -v owner=intruder -v runtime=app_runtime
rejects 'superuser runtime' app 'the runtime role must be a login' -v database=app -v owner=app_owner -v runtime=super_owner
rejects 'missing previous owner' app 'the previous owner role does not exist' "${VARS[@]}" -v previous_owner=nobody
q postgres 'CREATE ROLE unsafe_owner LOGIN BYPASSRLS; CREATE ROLE unsafe_runtime LOGIN NOINHERIT IN ROLE app_owner' >/dev/null
rejects 'owner bypass' app 'dedicated, unprivileged owner login' "${VARS[@]}" -v owner=unsafe_owner
rejects 'runtime member of owner' app 'NOINHERIT login without memberships' "${VARS[@]}" -v runtime=unsafe_runtime
rejects 'owner with a member' app 'role unsafe_runtime must not be a member of the owner role' "${VARS[@]}"
q postgres 'CREATE ROLE stats_owner LOGIN IN ROLE pg_read_all_stats; CREATE ROLE maintainer LOGIN; GRANT app_owner TO maintainer' >/dev/null
rejects 'owner member of a predefined role' app 'the owner role must not be a member of pg_read_all_stats' "${VARS[@]}" -v owner=stats_owner
rejects 'owner granted to a maintainer' app 'role maintainer must not be a member of the owner role' "${VARS[@]}"
# Every later step uses app_owner, which must again be a member of no role and have no members.
q postgres 'DROP ROLE super_owner, member_owner, unsafe_owner, unsafe_runtime, stats_owner, maintainer' >/dev/null
[ "$(q postgres "SELECT count(*) FROM pg_auth_members WHERE 'app_owner'::regrole IN (roleid, member)")" = 0 ] ||
    fail 'refusal roles left a membership of app_owner'
rejects 'public schema' app 'never public' "${VARS[@]}" -v schemas=auth,public
rejects 'system schema' app 'never public or a system schema' "${VARS[@]}" -v schemas=pg_catalog
rejects 'unknown table' app 'does not exist' "${VARS[@]}" -v 'tables=public."Missing"'
rejects 'unqualified table' app 'schema-qualified' "${VARS[@]}" -v 'tables="Orders"'
RUN_AS=app_owner rejects 'non-superuser session' app 'run as a superuser login' "${VARS[@]}"
docker exec -d -e PGAPPNAME=sleeper "$CONTAINER" psql -X -U postgres -d app -c 'SELECT pg_sleep(300)'
for ((i = 0; i < 20; i++)); do [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE application_name = 'sleeper'")" = 1 ] && break; sleep 0.5; done
rejects 'connected client' app 'other client connection(s)' "${VARS[@]}"
q postgres "SELECT count(*) FROM (SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = 'sleeper') t" >/dev/null
for ((i = 0; i < 20; i++)); do [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = 'app'")" = 0 ] && break; sleep 0.5; done
# Unexpected state on copies of app: <setup SQL in the copy>|<expected message>. c5 changes the database owner.
owners() {
    q "$1" "SELECT (SELECT pg_get_userbyid(datdba) FROM pg_database WHERE datname = current_database())
        || (SELECT string_agg(nspname || ':' || pg_get_userbyid(nspowner), ',' ORDER BY oid) FROM pg_namespace)
        || (SELECT string_agg(relname || ':' || pg_get_userbyid(relowner), ',' ORDER BY oid) FROM pg_class)"
}
CASES=(
    'CREATE TABLE auth.intruder_table (id int); ALTER TABLE auth.intruder_table OWNER TO intruder|auth.intruder_table belongs to intruder'
    "CREATE FUNCTION auth.extra() RETURNS int LANGUAGE sql AS 'SELECT 1'|function auth.extra() is not moved"
    "CREATE TYPE auth.mood AS ENUM ('ok')|type auth.mood is not moved"
    'ALTER SCHEMA audit OWNER TO intruder|schema audit belongs to intruder'
    'ALTER DATABASE c5 OWNER TO intruder|database c5 belongs to intruder'
    'ALTER TABLE auth."Users" RENAME TO missing_users|expected the application accounts'
    'CREATE TYPE auth.pair AS (a int)|auth.pair is a composite type'
    'CREATE TABLE auth.parted (id int) PARTITION BY RANGE (id); CREATE TABLE reporting.parted_1 PARTITION OF auth.parted FOR VALUES FROM (0) TO (10)|reporting.parted_1 inherits from auth.parted'
)
for i in "${!CASES[@]}"; do
    db="c$((i + 1))" setup_sql=${CASES[$i]%%|*} expect=${CASES[$i]#*|}
    q postgres "CREATE DATABASE $db TEMPLATE app" >/dev/null
    psql_as postgres "$db" -c "$setup_sql"
    snapshot=$(owners "$db")
    transfer "$db" -v "database=$db" -v owner=app_owner -v runtime=app_runtime -v apply=on
    if [ "$RC" = 0 ] || ! grep -qF "$expect" "$WORK/out"; then
        cat "$WORK/out" >&2
        fail "$db: expected '$expect'"
    fi
    [ "$(owners "$db")" = "$snapshot" ] || fail "$db: ownership changed"
    echo "ok: rejects $expect (exit $RC, unchanged)"
    q postgres "DROP DATABASE $db" >/dev/null
done
[ "$(inventory)" = "$(cat "$R/before.txt")" ] || fail 'refusal tests changed ownership'
# A derived project lists its own public tables explicitly; their owned sequence and index follow.
q postgres 'CREATE DATABASE c9 TEMPLATE app' >/dev/null
transfer c9 -v database=c9 -v owner=app_owner -v runtime=app_runtime -v 'tables=public.operator_notes' -v apply=on
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'listed table'; }
[ "$(q c9 "SELECT string_agg(relname || ':' || pg_get_userbyid(relowner), ',' ORDER BY relname) FROM pg_class
    WHERE relnamespace = 'public'::regnamespace AND relname LIKE 'operator_notes%'")" = \
    'operator_notes:app_owner,operator_notes_id_seq:app_owner,operator_notes_pkey:app_owner' ] || fail 'listed table not moved with its sequence'
[ "$(q c9 "SELECT pg_get_userbyid(proowner) FROM pg_proc WHERE proname = 'operator_noop'")" = postgres ] || fail 'listed table moved more'
q postgres 'DROP DATABASE c9' >/dev/null
echo 'ok: an explicitly listed public table moves with its identity sequence and index, nothing else in public'
# A client that connects while the changes run: a SHARE lock on pg_database, held from another database, stalls the
# first ALTER until a late client has connected; the check just before COMMIT must then roll everything back.
q postgres 'CREATE DATABASE c10 TEMPLATE app' >/dev/null
snapshot=$(owners c10)
docker exec -d -e PGAPPNAME=holder "$CONTAINER" psql -X -U postgres -d postgres \
    -c 'BEGIN; LOCK TABLE pg_catalog.pg_database IN SHARE MODE; SELECT pg_sleep(60); COMMIT;'
for ((i = 0; i < 40; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_locks WHERE relation = 'pg_database'::regclass AND mode = 'ShareLock' AND granted")" = 1 ] && break
    sleep 0.25
done
(transfer c10 -v database=c10 -v owner=app_owner -v runtime=app_runtime -v apply=on; echo "$RC" >"$WORK/late-rc") &
late=$!
for ((i = 0; i < 40; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = 'c10' AND wait_event_type = 'Lock'")" = 1 ] && break
    sleep 0.25
done
[ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = 'c10' AND wait_event_type = 'Lock'")" = 1 ] ||
    fail 'the transfer did not wait for the pg_database lock'
docker exec -d -e PGAPPNAME=late "$CONTAINER" psql -X -U postgres -d c10 -c 'SELECT pg_sleep(300)'
for ((i = 0; i < 20; i++)); do [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE application_name = 'late'")" = 1 ] && break; sleep 0.25; done
q postgres "SELECT count(*) FROM (SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE application_name = 'holder') t" >/dev/null
wait "$late"
if [ "$(cat "$WORK/late-rc")" = 0 ] || ! grep -qF 'client connection(s) opened during the transfer' "$WORK/out"; then
    cat "$WORK/out" >&2
    fail 'a client that connected during the transfer was not refused at commit'
fi
[ "$(owners c10)" = "$snapshot" ] || fail 'c10: ownership changed'
q postgres 'DROP DATABASE c10 WITH (FORCE)' >/dev/null
echo 'ok: a client connecting during the transfer rolls it back at commit (unchanged)'
# The review report lists what the transfer leaves alone, and does not refuse it.
q postgres 'CREATE DATABASE c11 TEMPLATE app' >/dev/null
q postgres 'CREATE ROLE watcher NOLOGIN IN ROLE intruder' >/dev/null
psql_as postgres c11 >/dev/null <<'SQL'
GRANT SELECT ON auth."Users" TO intruder;
CREATE FUNCTION public.touch() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER AS 'BEGIN RETURN NEW; END';
CREATE TRIGGER touch BEFORE UPDATE ON auth."Users" FOR EACH ROW EXECUTE FUNCTION public.touch();
ALTER DATABASE c11 SET work_mem = '8MB';
ALTER DATABASE c11 SET example.secret = 'must-remain-private';
ALTER DEFAULT PRIVILEGES FOR ROLE app_owner GRANT SELECT ON TABLES TO intruder;
SQL
transfer c11 -v database=c11 -v owner=app_owner -v runtime=app_runtime
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'review dry run'; }
if grep -qF 'must-remain-private' "$WORK/out"; then fail 'review printed a stored value'; fi
for line in 'intruder holds SELECT' 'inherits the grants of intruder' \
    'runs public.touch() owned by postgres as SECURITY DEFINER' 'every role: work_mem' 'new tables grant' \
    'public.operator_notes' 'public.operator_noop()' 'PUBLIC holds CONNECT, TEMPORARY'; do
    grep -qF -- "$line" "$WORK/out" || { cat "$WORK/out" >&2; fail "review is missing '$line'"; }
done
q postgres 'DROP DATABASE c11' >/dev/null
q postgres 'DROP ROLE watcher' >/dev/null
echo 'ok: the review lists grants, inherited access, triggers, settings, default privileges and public objects'

step 'Dry run'
transfer app "${VARS[@]}"
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'dry run'; }
grep -q 'dry run, rolled back' "$WORK/out" || fail 'dry run did not roll back'
[ "$(inventory)" = "$(cat "$R/before.txt")" ] || fail 'dry run changed ownership'
grep '^ALTER ' "$WORK/out" >"$R/undo-dry.sql"
echo "ok: $(wc -l <"$R/undo-dry.sql" | tr -d ' ') planned changes, nothing changed"

step 'Back up before transfer'
docker exec "$CONTAINER" pg_dump -U postgres -d app -Fc -f /tmp/before-transfer.dump

# In app: the database, the three application schemas, everything in them and the EF history table with its key.
expected() {
    awk -F'|' -v OFS='|' '$1 == "app" && (($2 == "database" && $4 == "app") ||
        ($2 == "schema" && ($4 == "auth" || $4 == "audit" || $4 == "hangfire")) ||
        ($3 == "auth" || $3 == "audit" || $3 == "hangfire") ||
        ($3 == "public" && $4 ~ /(EFMigrationsHistory|Assistant)/)) { $5 = "app_owner" } 1' "$R/before.txt" |
        LC_ALL=C sort
}
# Objects outside the scope: everything in database other, reporting and public in app (except the template tables).
unrelated_moved() {
    inventory | awk -F'|' '$1 == "other" || ($1 == "app" && ($3 == "reporting" || ($2 == "schema" && $4 == "reporting") ||
        ($3 == "public" && $4 !~ /(EFMigrationsHistory|Assistant)/)))' | grep -v -e '|postgres$' -e '|pg_database_owner$'
}
check_transferred() {
    inventory | LC_ALL=C sort | diff -u <(expected) - || fail "$1: ownership differs from the expected scope"
    fingerprint app | diff -u "$R/data-before.txt" - || fail "$1: data changed"
}

step 'Apply'
transfer app "${VARS[@]}" -v apply=on
if [ "$RC" != 0 ] || ! grep -q 'owner transfer: applied' "$WORK/out"; then
    cat "$WORK/out" >&2
    fail 'apply'
fi
grep '^ALTER ' "$WORK/out" >"$R/undo.sql"
diff -u "$R/undo-dry.sql" "$R/undo.sql" || fail 'apply plan differs from the dry run'
check_transferred apply
grep -c '|app_owner$' <(inventory) | sed 's/^/ok: data unchanged; objects now owned by app_owner: /'
unrelated_moved && fail 'an unrelated object moved'
echo 'ok: public.operator_notes, public.operator_noop, reporting.* and database other still belong to postgres'

step 'Repeat is a no-op'
transfer app "${VARS[@]}" -v apply=on
if [ "$RC" != 0 ] || grep -q '^ALTER ' "$WORK/out"; then
    cat "$WORK/out" >&2
    fail 'repeat planned changes'
fi
check_transferred repeat
echo 'ok: no changes planned or made'

step 'Undo with the printed statements, then transfer again'
psql_as postgres app -v ON_ERROR_STOP=1 -1 -f - <"$R/undo.sql" >/dev/null
[ "$(inventory)" = "$(cat "$R/before.txt")" ] || fail 'undo did not restore the original ownership'
echo 'ok: undo restored every original owner'
transfer app "${VARS[@]}" -v apply=on
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 're-apply'; }
check_transferred re-apply
echo 'ok: re-applied'

step 'Run the candidate --prepare-database twice as the new owner'
for attempt in 1 2; do
    prepare app || { tail -n 20 "$LOG" >&2; fail "prepare attempt $attempt"; }
    [ "$(history app)" = "$OLD_INITIAL $UPGRADE" ] || fail 'unexpected migration history'
    fingerprint app >"$R/data-after.txt"
    grep -v '__EFMigrationsHistory' "$R/data-before.txt" | grep -Fvxf "$R/data-after.txt" && fail 'pre-existing data changed'
    docker cp "$NEW/src/backend/database/verify-workspace-directory.sql" "$CONTAINER:/work/verify.sql" >/dev/null
    psql_as app_runtime app -f /work/verify.sql >/dev/null
    docker cp "$NEW/src/backend/database/verify-workspace-audit.sql" "$CONTAINER:/work/verify-audit.sql" >/dev/null
    psql_as app_runtime app -f /work/verify-audit.sql >/dev/null || fail 'runtime directory check'
    docker cp "$NEW/src/backend/database/verify-workspace-invitations.sql" "$CONTAINER:/work/verify-invitations.sql" >/dev/null
    psql_as app_runtime app -f /work/verify-invitations.sql >/dev/null || fail 'runtime invitation check'
    for artifact in verify-assistant-workspace-usage.sql verify-assistant-workspace-policy.sql verify-assistant-funding.sql verify-workspace-assistant-history.sql; do
        if [ -f "$NEW/src/backend/database/$artifact" ]; then
            docker cp "$NEW/src/backend/database/$artifact" "$CONTAINER:/work/$artifact" >/dev/null
            psql_as app_runtime app -f "/work/$artifact" >/dev/null || fail "runtime verification of $artifact"
        fi
    done
    # The upgrade leaves the deployment mode unset: the runtime sees an empty table it can only read, as its startup
    # check (RuntimeDatabaseVerifier.VerifyInstallationAsync) requires.
    [ "$(psql_as app_runtime app -At -c 'SELECT count(*) FROM auth."WorkspaceInstallation"')" = 0 ] ||
        fail 'the runtime does not see an empty installation table'
    for statement in 'INSERT INTO auth."WorkspaceInstallation" ("Singleton", "DefaultWorkspaceId", "Multiple") VALUES (true, gen_random_uuid(), false)' \
        'UPDATE auth."WorkspaceInstallation" SET "Multiple" = true' 'DELETE FROM auth."WorkspaceInstallation"' \
        'TRUNCATE auth."WorkspaceInstallation"'; do
        if psql_as app_runtime app -c "$statement" >"$LOG" 2>&1; then fail "runtime allowed: $statement"; fi
        grep -q 'permission denied' "$LOG" || { cat "$LOG" >&2; fail "unexpected failure: $statement"; }
    done
    echo "ok: attempt $attempt migrated to $UPGRADE, installed jobs, granted the runtime and passed its directory, audit, invitation and read-only installation checks"
done
unrelated_moved && fail 'preparation moved an unrelated object'
[ -z "$(q app "SELECT string_agg(format('%I.%I', schemaname, tablename), ', ') FROM pg_tables WHERE schemaname IN ('auth', 'audit', 'hangfire') AND tableowner <> 'app_owner'")" ] ||
    fail 'an application table is not owned by app_owner'
echo 'ok: unrelated objects untouched; every application table owned by app_owner'

step 'Rollback after preparation: restore the pre-transfer backup'
q postgres 'CREATE DATABASE restored' >/dev/null
docker exec "$CONTAINER" pg_restore -U postgres -d restored --exit-on-error /tmp/before-transfer.dump
fingerprint restored | diff -u "$R/data-before.txt" - || fail 'restored data differs'
[ "$(history restored)" = "$OLD_INITIAL" ] || fail 'restored history differs'
[ -z "$(q restored "SELECT string_agg(format('%I.%I', schemaname, tablename), ', ') FROM pg_tables WHERE schemaname NOT IN ('pg_catalog', 'information_schema') AND tableowner <> 'postgres'")" ] ||
    fail 'restored tables are not owned by postgres'
echo 'ok: the pre-transfer backup restores the original data, history and postgres ownership'

printf '\nPASS: owner transfer from postgres verified on a populated %s database, then %s --prepare-database\n' "$FROM" "$TO"
