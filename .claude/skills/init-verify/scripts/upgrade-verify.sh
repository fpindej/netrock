#!/usr/bin/env bash
# Template repo only. Rehearses the schema upgrade of an initialized application from a released
# tag to a candidate commit, on throwaway copies and a disposable PostgreSQL 18 container.
#
#   .claude/skills/init-verify/scripts/upgrade-verify.sh [--from <tag>] [--to <ref>] [--evidence <dir>]
#
# --from      released tag the application was initialized from (default v2.6.3)
# --to        committed candidate (default HEAD); uncommitted changes are not exported
# --evidence  new directory to copy the non-secret results into (migration, fingerprints, schemas)
#
# Steps: export both refs with git archive into a private temp dir, initialize each with the same
# synthetic name, generate the candidate's fresh Initial migration, then swap in the old
# migration history and let EF generate the upgrade migration from the old snapshot. The SQL that
# EF generates is applied with psql inside the container: the old Initial plus a populated
# fixture, a backup, the upgrade, then a fresh database from the candidate and a restore of the
# backup. Exit 0 means every check passed.
#
# Boundaries: no dev or production database (the container publishes no port); no change to the
# source checkout, git config or user secrets (git, APPDATA and TMPDIR point into the temp dir);
# shared NuGet and Docker image caches can be populated. Run the real database initializer
# in the disposable database network namespace, without starting the web host.
set -euo pipefail
umask 077
unset GIT_DIR GIT_WORK_TREE GIT_INDEX_FILE GIT_COMMON_DIR GIT_OBJECT_DIRECTORY GIT_ALTERNATE_OBJECT_DIRECTORIES

# This fixture expects an additive migration with at least one new table since the baseline.
FROM=v2.6.3
TO=HEAD
EVIDENCE=''
NAME=UpgradeCheck
MIGRATION=Upgrade
while [ $# -gt 0 ]; do
    case $1 in
        --from) FROM=${2:?--from needs a tag}; shift 2 ;;
        --to) TO=${2:?--to needs a ref}; shift 2 ;;
        --evidence) EVIDENCE=${2:?--evidence needs a directory}; shift 2 ;;
        -h | --help) sed -n '2,21p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown option: $1" >&2; exit 2 ;;
    esac
done

HERE=$(cd -P "$(dirname "$0")" && pwd -P)
FIXTURE="$HERE/upgrade-fixture.sql"
REPO=$(git -C "$HERE" rev-parse --show-toplevel)
FROM_SHA=$(git -C "$REPO" rev-parse --verify -q --end-of-options "$FROM^{commit}") || { echo "Unknown ref: $FROM" >&2; exit 2; }
TO_SHA=$(git -C "$REPO" rev-parse --verify -q --end-of-options "$TO^{commit}") || { echo "Unknown ref: $TO" >&2; exit 2; }
for tool in docker dotnet git tar lsof openssl; do
    command -v "$tool" >/dev/null || { echo "$tool not found" >&2; exit 2; }
done
docker info >/dev/null 2>&1 || { echo 'Docker is not running' >&2; exit 2; }
if [ -n "$EVIDENCE" ]; then
    mkdir "$EVIDENCE"
    EVIDENCE=$(cd -P "$EVIDENCE" && pwd -P)
fi

# --- Isolation and cleanup -------------------------------------------------------------------

WORK=$(mktemp -d "${TMPDIR:-/tmp}/upgrade-verify.XXXXXX")
WORK=$(cd -P "$WORK" && pwd -P)
chmod 700 "$WORK"
CONTAINER=''
RUN_ID=$(openssl rand -hex 16)
VOLUMES=()
SECRET_IDS=()
LOG="$WORK/step.log"
cleanup() {
    local rc=$? id
    # A signal can interrupt docker run after creation but before the ID reaches the shell.
    # Recover only this run's container. Other rehearsals can run on the same daemon.
    if [ -z "$CONTAINER" ] && [ -f "$WORK/starting" ]; then
        CONTAINER=$(docker ps -aq --no-trunc --filter "label=netrock.upgrade-run=$RUN_ID") || rc=1
    fi
    if docker inspect "netrock-seed-$RUN_ID" >/dev/null 2>&1; then
        docker rm -fv "netrock-seed-$RUN_ID" >/dev/null 2>&1 || rc=1
    fi
    if [ -n "$CONTAINER" ]; then docker rm -fv "$CONTAINER" >/dev/null 2>&1 || rc=1; fi
    case $WORK in */upgrade-verify.??????) rm -rf -- "$WORK" ;; esac
    local left=()
    [ -e "$WORK" ] && left+=("$WORK")
    [ -n "$CONTAINER" ] && docker inspect "$CONTAINER" >/dev/null 2>&1 && left+=("container $CONTAINER")
    for id in ${VOLUMES[@]+"${VOLUMES[@]}"}; do
        docker volume inspect "$id" >/dev/null 2>&1 && left+=("volume $id")
    done
    if [ ${#left[@]} -gt 0 ]; then
        echo "CLEANUP INCOMPLETE: ${left[*]}" >&2
        rc=1
    else
        echo "cleanup: verified gone: temp dir, ${#SECRET_IDS[@]} synthetic user-secrets stores${CONTAINER:+, container ${CONTAINER:0:12} and ${#VOLUMES[@]} volume(s)}"
    fi
    exit "$rc"
}
trap cleanup EXIT
trap 'echo "FAIL: line $LINENO" >&2' ERR
trap 'exit 130' INT
trap 'exit 143' TERM

mkdir "$WORK/tmp" "$WORK/appdata" "$WORK/home"
printf '[user]\n\tname = Upgrade Verify\n\temail = upgrade-verify@example.invalid\n[commit]\n\tgpgsign = false\n[tag]\n\tgpgsign = false\n[init]\n\tdefaultBranch = main\n' >"$WORK/gitconfig"
export GIT_CONFIG_GLOBAL="$WORK/gitconfig" GIT_CONFIG_NOSYSTEM=1
export APPDATA="$WORK/appdata" TMPDIR="$WORK/tmp"

step() { printf '\n== %s\n' "$*"; }
fail() {
    echo "FAIL: $*" >&2
    exit 1
}
# Runs a command with its output in $LOG; on failure shows the tail of that log.
run() {
    local rc=0
    "$@" >"$LOG" 2>&1 || rc=$?
    [ "$rc" = 0 ] || { tail -n 40 "$LOG" >&2; fail "$* (exit $rc)"; }
}

# --- Exports and init ------------------------------------------------------------------------

free_base() {
    local base=23000 p busy
    while [ "$base" -le 60000 ]; do
        busy=0
        for ((p = base; p <= base + 10; p++)); do
            if lsof -nP -iTCP:"$p" -sTCP:LISTEN >/dev/null 2>&1; then busy=1; break; fi
        done
        [ "$busy" = 0 ] && { echo "$base"; return 0; }
        base=$((base + 20))
    done
    return 1
}

# Do not pass application settings, credentials or database connection strings to init or EF.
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

init_export() {
    local ref=$1 dir=$2 port password id
    mkdir "$dir"
    git -C "$REPO" archive --format=tar "$ref" | tar -x -C "$dir"
    (cd "$dir" && isolated git init -q && isolated git add -A && isolated git commit -qm "export $ref")
    port=$(free_base) || fail 'no free port range for init preflight'
    password="Uv1-$(openssl rand -hex 24)"
    (cd "$dir" && isolated NETROCK_INIT_PASSWORD="$password" ./init.sh --name "$NAME" --port "$port" \
        --email upgrade-verify@example.test --yes --no-build --no-commit --no-aspire) >"$LOG" 2>&1 ||
        { tail -n 40 "$LOG" >&2; fail "init of $ref"; }
    # Releases before user secrets have no ID.
    id=$(sed -n 's:.*<UserSecretsId>\(.*\)</UserSecretsId>.*:\1:p' "$dir/src/backend/$NAME.WebApi/$NAME.WebApi.csproj")
    [ -z "$id" ] || SECRET_IDS+=("$id")
}

OLD="$WORK/old"
NEW="$WORK/new"
SQL="$WORK/sql"
mkdir "$SQL"
MIGRATIONS="src/backend/$NAME.Infrastructure/Persistence/Migrations"

step "Export and initialize $FROM (${FROM_SHA:0:9}) and $TO (${TO_SHA:0:9}) as $NAME"
init_export "$FROM_SHA" "$OLD"
init_export "$TO_SHA" "$NEW"
if [ ${#SECRET_IDS[@]} = 2 ] && [ "${SECRET_IDS[0]}" = "${SECRET_IDS[1]}" ]; then
    fail 'both exports share one UserSecretsId'
fi
for id in ${SECRET_IDS[@]+"${SECRET_IDS[@]}"}; do
    [ -f "$APPDATA/Microsoft/UserSecrets/$id/secrets.json" ] || fail "init stored no user secrets under APPDATA for $id"
done
echo "ok: both initialized; ${#SECRET_IDS[@]} distinct user-secrets store(s), only under the temp dir"

step 'Generate SQL with EF tools'
# init builds before it adds Initial, so ef must build again to see the migration.
(cd "$OLD" && run ef migrations script -o "$SQL/old-initial.sql")
initial=("$OLD/$MIGRATIONS"/*_Initial.cs)
[ ${#initial[@]} = 1 ] && [ -f "${initial[0]}" ] || fail "expected one Initial migration in the $FROM export"
OLD_INITIAL=$(basename "${initial[0]}" .cs)
(cd "$NEW" && run ef migrations script -o "$SQL/fresh.sql")
rm -rf "${NEW:?}/$MIGRATIONS"
cp -R "$OLD/$MIGRATIONS" "$NEW/$MIGRATIONS"
(cd "$NEW" && run ef migrations add "$MIGRATION" --output-dir Persistence/Migrations)
(cd "$NEW" && run ef migrations has-pending-model-changes)
(cd "$NEW" && run ef migrations script "$OLD_INITIAL" -o "$SQL/upgrade.sql")
upgrade=("$NEW/$MIGRATIONS"/*_"$MIGRATION".cs)
UPGRADE_CS=${upgrade[0]}
[ -f "$UPGRADE_CS" ] || fail 'EF generated no upgrade migration'
echo "old Initial: $OLD_INITIAL; upgrade: $(basename "$UPGRADE_CS" .cs)"

step 'Upgrade migration is additive'
UP_OPS=$(sed -n '/override void Up(/,/override void Down(/p' "$UPGRADE_CS" |
    grep -o 'migrationBuilder\.[A-Za-z]*' | sed 's/migrationBuilder\.//' | sort | uniq -c)
echo "$UP_OPS"
echo "$UP_OPS" | awk '$2 != "CreateTable" && $2 != "CreateIndex" { bad = 1 } END { exit bad }' ||
    fail 'Up() contains operations other than CreateTable/CreateIndex'
if grep -Eiq '(^|[^[:alnum:]_"])(DROP|RENAME)[[:space:]]' "$SQL/upgrade.sql"; then
    fail 'upgrade SQL drops or renames objects'
fi
echo 'ok: only CreateTable/CreateIndex; generated snapshot matches the candidate model'

# Preserve the real candidate entry point before replacing it with the startup probe.
(cd "$NEW" && run isolated dotnet build "src/backend/$NAME.WebApi" -c Release --no-restore -o "$WORK/owner")

# Only the two private exports are modified, after generating all migrations.
CUTOVER=src/backend/database/workspace-cutover.sql
has_cutover() { git -C "$REPO" cat-file -e "$TO_SHA:$CUTOVER" 2>/dev/null; }
if [ -f "$OLD/$CUTOVER" ]; then
    (cd "$OLD" && run isolated dotnet build "src/backend/$NAME.WebApi" -c Release --no-restore -o "$WORK/release-owner")
fi
for app in "$OLD" "$NEW"; do
    api="$app/src/backend/$NAME.WebApi"
    cp "$HERE/upgrade-seeder.cs" "$api/Program.cs"
    if [ "$app" = "$NEW" ] && has_cutover; then
        cp "$HERE/upgrade-cutover.cs" "$app/src/backend/$NAME.Infrastructure/UpgradeCutover.cs"
        sed '/^    await app.InitializeDatabaseAsync();/a\
    if (Environment.GetEnvironmentVariable("CUTOVER_PROBE") == "1") { await UpgradeCheck.Infrastructure.UpgradeCutover.RunAsync(app.Services); return; }
' "$HERE/upgrade-seeder.cs" >"$api/Program.cs"
    fi
    (cd "$app" && run isolated dotnet build "src/backend/$NAME.WebApi" -c Release --no-restore)
done

# --- Database --------------------------------------------------------------------------------

step 'Start a disposable PostgreSQL 18 container (no published port)'
pg_password=$(openssl rand -hex 24)
runtime_password=$(openssl rand -hex 24)
touch "$WORK/starting"
CONTAINER=$(POSTGRES_PASSWORD=$pg_password docker run --network none -d -e POSTGRES_PASSWORD \
    --label netrock.upgrade-verify=1 --label "netrock.upgrade-run=$RUN_ID" postgres:18) || fail 'docker run'
read -r -a VOLUMES <<<"$(docker inspect -f '{{range .Mounts}}{{.Name}} {{end}}' "$CONTAINER")"
for ((i = 0; i < 60; i++)); do
    docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q && break
    sleep 1
done
docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q || fail 'PostgreSQL did not start'
docker exec "$CONTAINER" postgres --version

psql_db() { docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d "$1" "${@:2}"; }
query() { psql_db "$1" -At -c "$2"; }
# EF writes a UTF-8 BOM that psql rejects.
apply_sql() {
    LC_ALL=C sed $'1s/^\xef\xbb\xbf//' "$2" | psql_db "$1" >"$LOG" 2>&1 || { tail -n 40 "$LOG" >&2; fail "apply $(basename "$2") to $1"; }
}
for db in upgraded fresh restored; do query postgres "CREATE DATABASE $db" >/dev/null; done

# Row count and content hash of every table except the migration history, one line each.
fingerprint() {
    psql_db "$1" -At <<'SQL'
SELECT format('SELECT %L || '' rows='' || count(*) || '' md5='' || coalesce(md5(string_agg(t::text, E''\n'' ORDER BY t::text)), ''-'') FROM %I.%I t',
              schemaname || '.' || tablename, schemaname, tablename)
FROM pg_tables
WHERE schemaname NOT IN ('pg_catalog', 'information_schema') AND tablename <> '__EFMigrationsHistory'
ORDER BY schemaname, tablename
\gexec
SQL
}
# Stored assignments and permission claims: user, role (scope, rank, system) and permission ('*' for grants-all).
grants() {
    query "$1" "SELECT DISTINCT u.\"NormalizedUserName\" || ' ' || r.\"Name\" || ' ' || r.\"Scope\" || ' ' || r.\"Rank\" || ' ' || r.\"System\" || ' ' ||
        coalesce(CASE WHEN r.\"GrantsAllPermissions\" THEN '*' END, rc.\"ClaimValue\", '(none)') AS g
        FROM auth.\"UserRoles\" ur JOIN auth.\"Users\" u ON u.\"Id\" = ur.\"UserId\" JOIN auth.\"Roles\" r ON r.\"Id\" = ur.\"RoleId\"
        LEFT JOIN auth.\"RoleClaims\" rc ON rc.\"RoleId\" = r.\"Id\" AND rc.\"ClaimType\" = 'permission' ORDER BY g"
}
history() { query "$1" 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY 1' | paste -sd' ' -; }
schema() {
    docker exec "$CONTAINER" pg_dump -U postgres -d "$1" --schema-only --no-owner --no-privileges \
        --restrict-key=upgradeverify
}
null_sessions() { query "$1" 'SELECT count(*) FROM auth."RefreshTokens" WHERE "SessionId" IS NULL'; }

R="$WORK/results"
mkdir "$R"

step "Apply $FROM Initial and the populated fixture"
apply_sql upgraded "$SQL/old-initial.sql"
apply_sql upgraded "$FIXTURE"
if [ -f "$OLD/$CUTOVER" ]; then
    # A v3 installation already has a workspace and must never repeat the legacy cutover.
    psql_db upgraded <<'SQL'
DO $$
DECLARE
    tenant uuid := gen_random_uuid();
    member uuid := gen_random_uuid();
    local_role uuid := gen_random_uuid();
BEGIN
    INSERT INTO auth."Workspaces" VALUES (tenant, 'Synthetic workspace', 'Active');
    INSERT INTO auth."WorkspaceInstallation" VALUES (true, tenant, false);
    INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "Suspended") VALUES
        (tenant, gen_random_uuid(), '00000000-0000-4000-8000-000000000204', true, false),
        (tenant, member, '00000000-0000-4000-8000-000000000203', false, false);
    INSERT INTO auth."WorkspaceRoles" VALUES (tenant, local_role, 'Assistant', 'ASSISTANT', 10);
    INSERT INTO auth."WorkspaceRolePermissions" VALUES (tenant, local_role, 'assistant.use');
    INSERT INTO auth."WorkspaceRoleAssignments" ("TenantId", "MembershipId", "RoleId") VALUES (tenant, member, local_role);
    INSERT INTO auth."AssistantWorkspacePolicies" VALUES (tenant, gen_random_uuid(), true, false, false, 40, 4);
END $$;
SQL
fi
fingerprint upgraded >"$R/before.txt"
grants upgraded >"$R/grants-before.txt"
cat "$R/before.txt"
NULL_SESSIONS=$(null_sessions upgraded)
[ "$NULL_SESSIONS" -gt 0 ] || fail 'the fixture has no refresh token without a session'
echo "grants: $(wc -l <"$R/grants-before.txt" | tr -d ' '); refresh tokens without a session: $NULL_SESSIONS"

# Reuse PostgreSQL's isolated loopback. Never pass a database URL from the host.
check_seeder() {
    local app=$1 snapshot=$2 database=${3:-upgraded} login=postgres password=$pg_password
    if [ -f "$app/src/backend/database/verify-workspace-directory.sql" ]; then
        login=directory_runtime
        password=$runtime_password
    fi
    local expected='Database initialization completed' require_cutover=0
    if [ "$snapshot" = after ] && has_cutover && [ ! -f "$OLD/$CUTOVER" ]; then
        expected='Startup refused before workspace cutover'
        require_cutover=1
    fi
    EXPECT_CUTOVER=$require_cutover PGDATABASE=$database PGUSER=$login PGPASSWORD=$password docker run --rm --ulimit core=0 --name "netrock-seed-$RUN_ID" --network "container:$CONTAINER" \
        --user "$(id -u):$(id -g)" -e PGDATABASE -e PGUSER -e PGPASSWORD -e EXPECT_CUTOVER --cap-drop ALL --security-opt no-new-privileges \
        -v "$app/src/backend/$NAME.WebApi/bin/Release/net10.0:/probe:ro" -w /probe mcr.microsoft.com/dotnet/aspnet:10.0 \
        dotnet "$NAME.WebApi.dll" >"$LOG" 2>&1 || { tail -n 20 "$LOG" >&2; fail "startup seeder for $snapshot"; }
    grep -Fxq "$expected" "$LOG" || fail "expected $expected"
    grep '^permission ' "$LOG" >"$WORK/catalog" || fail 'empty effective permission catalog'
    if [ "$snapshot" = after ]; then
        grep '^audit ' "$LOG" >"$WORK/actions" || fail 'empty audit action catalog'
    fi
    if [ -f "$R/catalog-$snapshot.txt" ]; then
        diff -u "$R/catalog-$snapshot.txt" "$WORK/catalog" || fail 'permission catalog changed after restart'
    else
        cp "$WORK/catalog" "$R/catalog-$snapshot.txt"
    fi
    grants "$database" | diff -u "$R/grants-before.txt" - || fail "startup changed grants in $snapshot"
    fingerprint "$database" | diff -u "$R/$snapshot.txt" - || fail "startup changed data in $snapshot"
    echo "ok: $expected, all rows and grants preserved ($snapshot)"
}

run_preparation() {
    ConnectionStrings__Database="Host=127.0.0.1;Database=${3:-deployed};Username=${4:-deployment_owner};Password=$owner_password" \
        docker run --rm --ulimit core=0 --name "netrock-seed-$RUN_ID" --network "container:$CONTAINER" \
        --user "$(id -u):$(id -g)" --cap-drop ALL --security-opt no-new-privileges \
        -e ConnectionStrings__Database -e DatabasePreparation__RuntimeRole=directory_runtime \
        -e DatabasePreparation__InitializeMultipleWorkspaces="${2:-false}" \
        -e JobScheduling__Enabled="$1" -e DOTNET_ENVIRONMENT=Production \
        -v "$WORK/${5:-owner}:/probe:ro" -w /probe mcr.microsoft.com/dotnet/aspnet:10.0 \
        dotnet "$NAME.WebApi.dll" --prepare-database >"$LOG" 2>&1
}
owner_password=$(openssl rand -hex 24)
step 'Run the release startup seeder before backup'
if [ -f "$OLD/$CUTOVER" ]; then
    # Current releases require forced policies and a restricted runtime login.
    # Prepare a clone, leaving the raw migration schema untouched for the EF parity and restore checks.
    OWNER_PASSWORD=$owner_password RUNTIME_PASSWORD=$runtime_password docker exec -i -e OWNER_PASSWORD -e RUNTIME_PASSWORD \
        "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres <<'SQL'
\getenv owner_password OWNER_PASSWORD
\getenv runtime_password RUNTIME_PASSWORD
CREATE ROLE release_owner LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD :'owner_password';
CREATE ROLE directory_runtime LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS PASSWORD :'runtime_password';
CREATE DATABASE baseline OWNER release_owner;
SQL
    docker exec "$CONTAINER" pg_dump -U postgres -d upgraded -Fc -f /tmp/baseline.dump
    docker exec "$CONTAINER" pg_restore -U postgres -d baseline --role=release_owner --exit-on-error --no-owner /tmp/baseline.dump
    run_preparation false false baseline release_owner release-owner || { tail -n 20 "$LOG" >&2; fail 'release preparation'; }
    check_seeder "$OLD" before baseline
else
    check_seeder "$OLD" before
fi

step 'Back up before migrating'
docker exec "$CONTAINER" pg_dump -U postgres -d upgraded -Fc -f /tmp/before-upgrade.dump
echo "backup: $(docker exec "$CONTAINER" stat -c %s /tmp/before-upgrade.dump) bytes"

step "Apply the upgrade migration ($MIGRATION)"
apply_sql upgraded "$SQL/upgrade.sql"
fingerprint upgraded >"$R/after.txt"
grants upgraded >"$R/grants-after.txt"
echo "history: $(history upgraded)"
[ "$(history upgraded)" = "$OLD_INITIAL $(basename "$UPGRADE_CS" .cs)" ] || fail 'unexpected migration history'

if [ -f "$OLD/$CUTOVER" ]; then
    step "Upgrade the installation already secured by $FROM"
    for attempt in 1 2; do
        run_preparation false false baseline release_owner ||
            { tail -n 20 "$LOG" >&2; fail "in-place preparation attempt $attempt"; }
        [ "$(history baseline)" = "$(history upgraded)" ] || fail 'in-place migration history mismatch'
        check_seeder "$NEW" after baseline
    done
    query postgres 'DROP DATABASE baseline' >/dev/null
    query postgres 'DROP ROLE directory_runtime, release_owner' >/dev/null
fi

step 'Retained data and stored grants'
diff "$R/before.txt" "$R/after.txt" >"$WORK/table.diff" || [ "$?" = 1 ] || fail 'could not compare table fingerprints'
CHANGED=$(sed -n 's/^< //p' "$WORK/table.diff")
[ -z "$CHANGED" ] || fail "pre-existing tables changed or vanished:
$CHANGED"
echo "ok: all $(wc -l <"$R/before.txt" | tr -d ' ') pre-existing tables keep their row count and content hash"
grep -E '^auth\.(Users|Roles|RoleClaims|UserRoles|RefreshTokens) ' "$R/after.txt"
diff "$R/grants-before.txt" "$R/grants-after.txt" >/dev/null || fail 'stored grants changed'
echo "ok: stored grants identical ($(wc -l <"$R/grants-after.txt" | tr -d ' ') user/permission rows, no new grant)"
[ "$(null_sessions upgraded)" = "$NULL_SESSIONS" ] || fail 'refresh tokens without a session changed'
echo "ok: all $NULL_SESSIONS refresh tokens without a session retained (no backfill, no invalidation)"

step 'New tables are empty'
ADDED=$(sed -n 's/^> //p' "$WORK/table.diff")
[ -n "$ADDED" ] || fail 'the upgrade added no table'
echo "$ADDED"
if echo "$ADDED" | grep -qv ' rows=0 '; then fail 'a new table has rows'; fi
CREATED=$(grep -c 'migrationBuilder.CreateTable' "$UPGRADE_CS")
[ "$(echo "$ADDED" | wc -l | tr -d ' ')" = "$CREATED" ] || fail "added tables do not match the $CREATED CreateTable calls"
echo "ok: $CREATED new tables, all empty"

step 'Schema parity: upgraded vs fresh candidate'
apply_sql fresh "$SQL/fresh.sql"
schema upgraded >"$R/schema-upgraded.sql"
schema fresh >"$R/schema-fresh.sql"
if ! diff -u "$R/schema-fresh.sql" "$R/schema-upgraded.sql" >"$R/schema.diff"; then
    cat "$R/schema.diff"
    fail 'upgraded schema differs from a fresh install of the candidate'
fi
echo "ok: pg_dump --schema-only identical ($(wc -l <"$R/schema-fresh.sql" | tr -d ' ') lines)"

step 'Backup recovery'
docker exec "$CONTAINER" pg_restore -U postgres -d restored --exit-on-error --no-owner /tmp/before-upgrade.dump ||
    fail 'pg_restore'
fingerprint restored >"$R/restored.txt"
diff "$R/before.txt" "$R/restored.txt" >/dev/null || fail 'restored data differs from the pre-upgrade fingerprint'
[ "$(history restored)" = "$OLD_INITIAL" ] || fail 'restored migration history is not the old one'
echo "ok: restore matches the pre-upgrade fingerprint; history: $(history restored)"
apply_sql restored "$SQL/upgrade.sql"
fingerprint restored | diff "$R/after.txt" - >/dev/null || fail 're-upgraded restore differs from the upgraded database'
echo 'ok: re-running the upgrade on the restore gives the same result'

# Historical candidates predate the installer. If tracked, init must preserve it.
POLICY=src/backend/database/workspace-directory-row-security.sql
VERIFY=src/backend/database/verify-workspace-directory.sql
AUDIT_POLICY=src/backend/database/workspace-audit-row-security.sql
AUDIT_VERIFY=src/backend/database/verify-workspace-audit.sql
INVITATION_POLICY=src/backend/database/workspace-invitation-row-security.sql
INVITATION_VERIFY=src/backend/database/verify-workspace-invitations.sql
USAGE_POLICY=src/backend/database/assistant-workspace-usage-row-security.sql
USAGE_VERIFY=src/backend/database/verify-assistant-workspace-usage.sql
has_usage() { git -C "$REPO" cat-file -e "$TO_SHA:$USAGE_POLICY" 2>/dev/null; }
HISTORY_POLICY=src/backend/database/workspace-assistant-history-row-security.sql
HISTORY_VERIFY=src/backend/database/verify-workspace-assistant-history.sql
has_history() { git -C "$REPO" cat-file -e "$TO_SHA:$HISTORY_POLICY" 2>/dev/null; }
CHAT_POLICY=src/backend/database/assistant-workspace-policy-row-security.sql
CHAT_VERIFY=src/backend/database/verify-assistant-workspace-policy.sql
has_chat_policy() { git -C "$REPO" cat-file -e "$TO_SHA:$CHAT_POLICY" 2>/dev/null; }
FUNDING_POLICY=src/backend/database/assistant-funding-row-security.sql
FUNDING_VERIFY=src/backend/database/verify-assistant-funding.sql
has_funding() { git -C "$REPO" cat-file -e "$TO_SHA:$FUNDING_POLICY" 2>/dev/null; }
has_owner_offers() { git -C "$REPO" cat-file -e "$TO_SHA:src/backend/MyProject.Infrastructure/Tenancy/Directory/WorkspaceOwnerOffer.cs" 2>/dev/null; }
has_installation() { git -C "$REPO" cat-file -e "$TO_SHA:src/backend/MyProject.Infrastructure/Tenancy/Directory/WorkspaceInstallation.cs" 2>/dev/null; }
has_support() { grep -q WorkspaceSupportGrants "$NEW/$POLICY"; }
has_audit() { git -C "$REPO" cat-file -e "$TO_SHA:$AUDIT_POLICY" 2>/dev/null; }
has_invitations() { git -C "$REPO" cat-file -e "$TO_SHA:$INVITATION_POLICY" 2>/dev/null; }
if git -C "$REPO" cat-file -e "$TO_SHA:$POLICY" 2>/dev/null; then
    step 'Apply the directory policies as a non-superuser owner after migrations'
    query postgres 'CREATE ROLE directory_owner NOLOGIN NOSUPERUSER NOBYPASSRLS'
    if git -C "$REPO" cat-file -e "$TO_SHA:$VERIFY" 2>/dev/null; then
        RUNTIME_PASSWORD=$runtime_password docker exec -i -e RUNTIME_PASSWORD "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres <<'SQL'
\getenv password RUNTIME_PASSWORD
CREATE ROLE directory_runtime LOGIN NOINHERIT NOSUPERUSER NOBYPASSRLS PASSWORD :'password';
SQL
    fi
    for db in fresh upgraded restored; do
        psql_db "$db" <<'SQL'
GRANT USAGE ON SCHEMA auth TO directory_owner;
ALTER TABLE auth."Workspaces" OWNER TO directory_owner;
ALTER TABLE auth."WorkspaceMemberships" OWNER TO directory_owner;
ALTER TABLE auth."WorkspaceRoles" OWNER TO directory_owner;
ALTER TABLE auth."WorkspaceRoleAssignments" OWNER TO directory_owner;
ALTER TABLE auth."WorkspaceRolePermissions" OWNER TO directory_owner;
SQL
        expected_counts='5|9|9'
        if has_owner_offers; then
            query "$db" 'ALTER TABLE auth."WorkspaceOwnerOffers" OWNER TO directory_owner'
            expected_counts='6|13|13'
        fi
        if has_support; then
            query "$db" 'ALTER TABLE auth."WorkspaceSupportGrants" OWNER TO directory_owner'
            expected_counts='7|18|18'
        fi
        psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$POLICY"
        policy_counts=$(query "$db" "SELECT count(DISTINCT c.oid), count(p.oid),
            count(p.oid) FILTER (WHERE p.polpermissive AND obj_description(p.oid, 'pg_policy') = 'workspace-directory-row-security v1')
            FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
            WHERE c.relowner = 'directory_owner'::regrole AND c.relnamespace = 'auth'::regnamespace
              AND c.relkind = 'r' AND c.relrowsecurity AND c.relforcerowsecurity")
        [ "$policy_counts" = "$expected_counts" ] || fail "$db expected $expected_counts forced table and policy counts, got $policy_counts"
        if has_audit; then
            psql_db "$db" <<'SQL'
GRANT USAGE ON SCHEMA audit TO directory_owner;
ALTER TABLE audit."WorkspaceAuditEvents" OWNER TO directory_owner;
SQL
            psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$AUDIT_POLICY"
            audit_counts=$(query "$db" "SELECT count(DISTINCT c.oid), count(p.oid),
                count(p.oid) FILTER (WHERE p.polpermissive AND obj_description(p.oid, 'pg_policy') = 'workspace-audit-row-security v1')
                FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
                WHERE c.oid = 'audit.\"WorkspaceAuditEvents\"'::regclass AND c.relowner = 'directory_owner'::regrole
                  AND c.relkind = 'r' AND c.relrowsecurity AND c.relforcerowsecurity")
            [ "$audit_counts" = '1|2|2' ] || fail "$db expected one forced receipt table with two v1 policies, got $audit_counts"
        fi
        if has_usage; then
            query "$db" 'ALTER TABLE auth."AssistantWorkspaceUsage" OWNER TO directory_owner'
            psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$USAGE_POLICY"
        fi
        if has_history; then
            query "$db" 'ALTER TABLE auth."WorkspaceConversations" OWNER TO directory_owner; ALTER TABLE auth."WorkspaceExchanges" OWNER TO directory_owner'
            psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$HISTORY_POLICY"
        fi
        if has_chat_policy; then
            query "$db" 'ALTER TABLE auth."AssistantWorkspacePolicies" OWNER TO directory_owner'
            psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$CHAT_POLICY"
        fi
        if has_funding; then
            query "$db" 'ALTER TABLE auth."AssistantWorkspaceKeys" OWNER TO directory_owner; ALTER TABLE auth."AssistantFundingUsage" OWNER TO directory_owner'
            psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$FUNDING_POLICY"
        fi
        if has_invitations; then
            query "$db" 'ALTER TABLE auth."WorkspaceInvitations" OWNER TO directory_owner'
            psql_db "$db" -c 'SET ROLE directory_owner' -f - <"$NEW/$INVITATION_POLICY"
            invitation_counts=$(query "$db" "SELECT count(DISTINCT c.oid), count(p.oid),
                count(p.oid) FILTER (WHERE p.polpermissive AND obj_description(p.oid, 'pg_policy') = 'workspace-invitation-row-security v1')
                FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
                WHERE c.oid = 'auth.\"WorkspaceInvitations\"'::regclass AND c.relowner = 'directory_owner'::regrole
                  AND c.relkind = 'r' AND c.relrowsecurity AND c.relforcerowsecurity")
            [ "$invitation_counts" = '1|5|5' ] || fail "$db expected one forced invitation table with five v1 policies, got $invitation_counts"
        fi
        if git -C "$REPO" cat-file -e "$TO_SHA:$VERIFY" 2>/dev/null; then
            psql_db "$db" <<'SQL'
GRANT USAGE ON SCHEMA auth TO directory_runtime;
GRANT SELECT ON public."__EFMigrationsHistory" TO directory_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON auth."Users", auth."Roles", auth."RoleClaims", auth."UserRoles" TO directory_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON auth."Workspaces", auth."WorkspaceMemberships", auth."WorkspaceRoles",
    auth."WorkspaceRoleAssignments", auth."WorkspaceRolePermissions" TO directory_runtime;
SQL
            if has_support; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE ("EndedAt", "EndReason", "EndedByUserId") ON auth."WorkspaceSupportGrants" TO directory_runtime'
            fi
            if has_installation; then
                query "$db" 'GRANT SELECT ON auth."WorkspaceInstallation" TO directory_runtime'
            fi
            if has_owner_offers; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE, DELETE ON auth."WorkspaceOwnerOffers" TO directory_runtime'
            fi
            if has_audit; then
                psql_db "$db" <<'SQL'
GRANT USAGE ON SCHEMA audit TO directory_runtime;
GRANT SELECT, INSERT ON audit."WorkspaceAuditEvents" TO directory_runtime;
SQL
            fi
            docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$VERIFY"
            if has_audit; then
                docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$AUDIT_VERIFY"
            fi
            if has_usage; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE ON auth."AssistantWorkspaceUsage" TO directory_runtime'
                docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$USAGE_VERIFY"
            fi
            if has_history; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE, DELETE ON auth."WorkspaceConversations" TO directory_runtime; GRANT SELECT, INSERT ON auth."WorkspaceExchanges" TO directory_runtime'
                docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$HISTORY_VERIFY"
            fi
            if has_chat_policy; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE ON auth."AssistantWorkspacePolicies" TO directory_runtime'
                docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$CHAT_VERIFY"
            fi
            if has_funding; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE ON auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage" TO directory_runtime'
                docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$FUNDING_VERIFY"
            fi
            if has_invitations; then
                query "$db" 'GRANT SELECT, INSERT, UPDATE, DELETE ON auth."WorkspaceInvitations" TO directory_runtime'
                docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U directory_runtime -d "$db" <"$NEW/$INVITATION_VERIFY"
            fi
            echo "ok: verified directory ownership, grants and policies as the runtime login on $db"
        fi
        schema "$db" >"$R/protected-$db.sql"
    done
    for db in upgraded restored; do
        if [ "$db" = restored ] && [ -f "$OLD/$CUTOVER" ]; then
            # pg_restore rewrites varchar-array CHECK casts (one array cast becomes one per element).
            # Reparse both full schemas in PostgreSQL before comparing. Keep the raw EF comparison above.
            for source in fresh restored; do
                query postgres "CREATE DATABASE canonical_$source" >/dev/null
                apply_sql "canonical_$source" "$R/protected-$source.sql"
                schema "canonical_$source" >"$WORK/canonical-$source.sql"
            done
            diff -u "$WORK/canonical-fresh.sql" "$WORK/canonical-restored.sql" || fail 'restored schema differs after reparse'
        else
            diff -u "$R/protected-fresh.sql" "$R/protected-$db.sql" || fail "protected schema differs on $db"
        fi
        fingerprint "$db" | diff "$R/after.txt" - || fail "policy installation changed data on $db"
    done
    echo 'ok: forced directory policies on fresh, upgraded and restored schemas, existing rows unchanged'
fi

step 'Run the candidate startup seeder twice against the upgrade'
check_seeder "$NEW" after
check_seeder "$NEW" after

step 'Rehearse the actual owner command on a separate copy of the populated backup'
OWNER_PASSWORD=$owner_password docker exec -i -e OWNER_PASSWORD "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d postgres <<'SQL'
\getenv password OWNER_PASSWORD
CREATE ROLE deployment_owner LOGIN NOSUPERUSER NOBYPASSRLS PASSWORD :'password';
CREATE DATABASE deployed OWNER deployment_owner;
SQL
docker exec "$CONTAINER" pg_restore -U postgres -d deployed --role=deployment_owner --exit-on-error --no-owner /tmp/before-upgrade.dump
prepare_deployed() {
    run_preparation "$1" || { tail -n 20 "$LOG" >&2; fail "owner preparation with jobs=$1"; }
}
for attempt in 1 2; do
    echo "preparing deployment attempt $attempt"
    prepare_deployed false
    [ "$(history deployed)" = "$(history upgraded)" ] || fail 'owner migration history mismatch'
    schema deployed | diff -u "$R/protected-restored.sql" - || fail 'owner command and offline schemas differ'
    check_seeder "$NEW" after deployed
done
echo 'ok: owner migration, grants, forced policies and restricted startup match the offline upgrade on both attempts'

if [ -f "$OLD/$CUTOVER" ]; then
    step 'Refuse changing the existing workspace mode'
    if run_preparation false true; then fail 'preparation changed the existing workspace mode'; fi
    grep -Fq 'InitializeMultipleWorkspaces cannot change an existing installation' "$LOG" ||
        { tail -n 20 "$LOG" >&2; fail 'unexpected mode change failure'; }
    fingerprint deployed | diff -u "$R/after.txt" - || fail 'refused mode change changed application data'
elif has_cutover; then
    step "Refuse fresh opt-in on a migrated $FROM installation awaiting cutover"
    if run_preparation false true; then
        fail 'legacy installation accepted a fresh multiple-workspace opt-in'
    fi
    grep -Fq 'InitializeMultipleWorkspaces cannot upgrade a legacy installation' "$LOG" ||
        { tail -n 20 "$LOG" >&2; fail 'unexpected legacy opt-in failure'; }
    fingerprint deployed | diff -u "$R/after.txt" - || fail 'refused opt-in changed application data'
    step 'Consume the offline offer with the real restricted application services'
    prepare_deployed true
    [ "$(query deployed "SELECT to_regclass('hangfire.job') IS NOT NULL")" = t ] || fail 'job storage missing'
    # Match the reconciled lock in the refusal matrix.
    psql_db deployed <<'SQL'
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('00000000-0000-4000-8000-000000000771', NULL, 'AdminLockUser', 'User', '00000000-0000-4000-8000-000000000207',
    '{"source":"legacy-lock-reconciliation v1"}', '2026-12-01');
INSERT INTO auth."AdministrativeLocks" VALUES ('00000000-0000-4000-8000-000000000207','00000000-0000-4000-8000-000000000771');
INSERT INTO auth."OwnershipRevocations" SELECT * FROM auth."AdministrativeLocks";
SQL
    cutover() {
        docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U deployment_owner -d deployed "$@" -f - <"$NEW/$CUTOVER"
    }
    inv=$(cutover | sed -n 's/^ *inventory *| *\([0-9a-f]\{64\}\) *|.*/\1/p')
    [ -n "$inv" ] || fail 'cutover inventory missing'
    decide=(-v workspace_name='Operations' -v first_owner=00000000-0000-4000-8000-000000000204 -v incident=CHG-828 -v actor=upgrade -v inventory="$inv")
    fingerprint deployed >"$WORK/pre-cutover"
    cutover "${decide[@]}" >"$LOG"
    fingerprint deployed | diff "$WORK/pre-cutover" - || fail 'dry run changed data'
    cutover "${decide[@]}" -v apply=on >"$LOG"
    cutover_probe() {
        PGDATABASE=deployed PGUSER=directory_runtime PGPASSWORD=$runtime_password CUTOVER_PROBE=$1 \
            docker run --rm --ulimit core=0 --name "netrock-seed-$RUN_ID" --network "container:$CONTAINER" \
            --user "$(id -u):$(id -g)" -e PGDATABASE -e PGUSER -e PGPASSWORD -e CUTOVER_PROBE --cap-drop ALL --security-opt no-new-privileges \
            -v "$NEW/src/backend/$NAME.WebApi/bin/Release/net10.0:/probe:ro" -w /probe mcr.microsoft.com/dotnet/aspnet:10.0 \
            dotnet "$NAME.WebApi.dll" >"$LOG" 2>&1
    }
    verify_restart() {
        fingerprint deployed >"$WORK/pre-restart"
        if ! cutover_probe 0 || ! grep -Fxq 'Database initialization completed' "$LOG"; then
            tail -n 15 "$LOG" >&2
            fail 'restricted startup after workspace cutover'
        fi
        fingerprint deployed | diff "$WORK/pre-restart" - || fail 'restart changed application data'
        grants deployed | diff "$R/grants-before.txt" - || fail 'restart changed global grants'
    }
    verify_restart
    verify_restart
    # Only the synthetic session helper needs this marker. Exercise the real cutover without it.
    query deployed 'CREATE SCHEMA test_disposable'
    if ! cutover_probe 1 || ! grep -Fxq 'Workspace offer accepted exactly once' "$LOG"; then
        tail -n 20 "$LOG" >&2
        fail 'application cutover probe'
    fi
    [ "$(query deployed "SELECT count(*) FROM audit.\"WorkspaceAuditEvents\" WHERE \"Action\"='workspace.owner_accepted'")" = 1 ] ||
        fail 'expected one workspace owner receipt'
    verify_restart
    echo 'ok: startup blocked before cutover, restarts preserved rows and grants, operator excluded, owner accepted once'
fi

# Stored grants cannot prove unchanged semantics for a wildcard or a renamed permission.
step "Role catalog guard ($FROM..$TO)"
PERMISSIONS=src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs
ROLES=src/backend/MyProject.Application/Identity/Constants/AppRoles.cs
for path in src/backend/MyProject.Infrastructure/Identity/Services/RoleRankRules.cs "$ROLES" "$PERMISSIONS"; do
    for sha in "$FROM_SHA" "$TO_SHA"; do
        git -C "$REPO" cat-file -e "$sha:$path" 2>/dev/null || fail "seeder guard: $path is missing in ${sha:0:9}"
    done
    [ "$path" = "$PERMISSIONS" ] && continue
    git -C "$REPO" diff --quiet "$FROM_SHA" "$TO_SHA" -- "$path" && continue
    [ "$path" = "$ROLES" ] || fail "review rank rules in $path"
    old_roles=$(git -C "$REPO" rev-parse "$FROM_SHA:$ROLES")
    new_roles=$(git -C "$REPO" rev-parse "$TO_SHA:$ROLES")
    case "$old_roles:$new_roles" in
        63090e276e86c6d9bfe76f5f20db38b209d55d99:81a5e0038d66d09562dd19211246d792d4c65ef7)
            # Only comments and creation-time descriptions changed. Existing descriptions are operator-editable.
            echo 'reviewed: clarify platform and legacy role descriptions on new installations'
            ;;
        *) fail "review role definitions in $path" ;;
    esac
done

# Pin the reviewed source pair as well as the compiled scope/code delta. Never allow a new grant
# just because it has the same name as an approved one in a different version of the catalog.
old_catalog=$(git -C "$REPO" rev-parse "$FROM_SHA:$PERMISSIONS")
new_catalog=$(git -C "$REPO" rev-parse "$TO_SHA:$PERMISSIONS")
cp "$R/catalog-before.txt" "$WORK/expected"
if [ "$old_catalog" != "$new_catalog" ]; then
    case "$old_catalog:$new_catalog" in
        1788343e2a3663ecffcfdaf277a77c949d53adf4:1f95affc92e8798de60bd5ecf5b7cdffcf8f4523)
            echo 'permission Tenant assistant.workspace_keys' >>"$WORK/expected"
            echo 'reviewed: the only new permission since v3.2.0 is a local workspace grant (#927)'
            ;;
        f465c22603316fd3c8ca72048252f8c5ed17eeed:6723f28040f44341b665733b3612daee8f863872|\
        f465c22603316fd3c8ca72048252f8c5ed17eeed:1788343e2a3663ecffcfdaf277a77c949d53adf4|\
        f465c22603316fd3c8ca72048252f8c5ed17eeed:1f95affc92e8798de60bd5ecf5b7cdffcf8f4523)
            if [ "$new_catalog" = 1f95affc92e8798de60bd5ecf5b7cdffcf8f4523 ]; then
                echo 'permission Tenant assistant.workspace_keys' >>"$WORK/expected"
                echo 'reviewed: workspace billing requires an owner or explicit local grant, never imported (#927)'
            fi
            if [ "$new_catalog" != 6723f28040f44341b665733b3612daee8f863872 ]; then
                echo 'permission Tenant workspace.members.manage' >>"$WORK/expected"
                echo 'reviewed: owners gain the local catalog, member delegation is opt-in and never imported (#916)'
            fi
            for grant in users.view users.view_pii users.manage users.assign_roles users.manage_2fa roles.view roles.manage; do
                echo "permission Platform platform.$grant" >>"$WORK/expected"
            done
            echo 'reviewed: global administration requires platform grants, legacy grants are not promoted'
            echo 'permission Platform platform_operators.recover' >>"$WORK/expected"
            echo 'permission Platform workspaces.manage' >>"$WORK/expected"
            echo 'reviewed: platform wildcard gains operator directory management without membership (#827)'
            echo 'reviewed: platform wildcard gains peer recovery, subject to live operator checks (#600)'
            ;;
        *) fail 'unreviewed permission catalog change: audit effective access, including wildcard roles' ;;
    esac
fi
LC_ALL=C sort "$WORK/expected" >"$WORK/expected-sorted"
LC_ALL=C sort "$R/catalog-after.txt" >"$WORK/actual-sorted"
diff -u "$WORK/expected-sorted" "$WORK/actual-sorted" || fail 'unexpected permission code or scope change'
echo 'ok: role authority and ranks unchanged, compiled permission catalog matches reviewed scope changes'

if has_cutover; then
    # Pin the list of previously inert claims against the actual compiled grant delta.
    awk 'NR == FNR { seen[$0] = 1; next } $2 == "Platform" && !($0 in seen) { print $3 }' \
        "$R/catalog-before.txt" "$R/catalog-after.txt" | LC_ALL=C sort >"$WORK/new-grants"
    awk -F"'" '/c\."ClaimValue" IN \(/,/\);/ { for (i = 2; i <= NF; i += 2) print $i }' \
        "$NEW/$CUTOVER" | LC_ALL=C sort >"$WORK/blocked-grants"
    # When the baseline already shipped cutover, keep its existing denylist too.
    if [ -f "$OLD/$CUTOVER" ]; then
        awk -F"'" '/c\."ClaimValue" IN \(/,/\);/ { for (i = 2; i <= NF; i += 2) print $i }' \
            "$OLD/$CUTOVER" >>"$WORK/new-grants"
        LC_ALL=C sort -u -o "$WORK/new-grants" "$WORK/new-grants"
    fi
    diff -u "$WORK/new-grants" "$WORK/blocked-grants" || fail 'cutover must reject every newly recognized platform grant'

    # Offline receipts use a literal action immediately following the two ID columns.
    awk -F"'" '/INSERT INTO audit\."AuditEvents"/ {
        if (getline <= 0 || $1 !~ /, NULL, *$/ || !$2) exit 1
        print $2
    }' "$NEW"/src/backend/database/*.sql >"$WORK/receipts" || fail 'review offline audit receipt format'
    [ -s "$WORK/receipts" ] || fail 'no offline receipts found'
    while IFS= read -r action; do
        grep -Fxq "audit $action" "$WORK/actions" || fail "offline action missing from audit filters: $action"
    done <"$WORK/receipts"
    echo 'ok: cutover checks all newly recognized platform grants and offline receipts are filterable'
fi

if [ -n "$EVIDENCE" ]; then
    cp "$R"/* "$UPGRADE_CS" "$SQL/upgrade.sql" "$EVIDENCE/"
    echo "evidence: $EVIDENCE"
fi
printf '\nPASS: %s -> %s upgrade verified\n' "$FROM" "$TO"
