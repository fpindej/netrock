#!/usr/bin/env bash
# Template repo only. Verifies src/backend/database/legacy-lock-worklist.sql and legacy-lock-reconciliation.sql on a
# disposable PostgreSQL 18 container loaded with an upgraded v2.6.3 schema and the populated upgrade fixture.
#
#   .claude/skills/init-verify/scripts/legacy-lock-verify.sh [--schema <schema-upgraded.sql>]
#
# --schema  pg_dump --schema-only of an upgraded database, as upgrade-verify.sh --evidence writes it. Without it,
#           this script runs upgrade-verify.sh (unchanged) into its temp dir first.
#
# Require the actual migrated schema. Every rejected case must fail with its own message and leave the database
# fingerprint unchanged. The SQL is run without -v ON_ERROR_STOP to prove the files stop on their own.
set -euo pipefail
umask 077

SCHEMA=''
while [ $# -gt 0 ]; do
    case $1 in
        --schema) SCHEMA=${2:?--schema needs a file}; shift 2 ;;
        -h | --help) sed -n '2,12p' "$0"; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

HERE=$(cd -P "$(dirname "$0")" && pwd -P)
REPO=$(cd -P "$HERE/../../../.." && pwd -P)
SQLDIR="$REPO/src/backend/database"
for tool in docker openssl; do
    command -v "$tool" >/dev/null || { echo "$tool not found" >&2; exit 2; }
done
docker info >/dev/null 2>&1 || { echo 'Docker is not running' >&2; exit 2; }

WORK=$(mktemp -d "${TMPDIR:-/tmp}/legacy-lock-verify.XXXXXX")
CONTAINER=''
cleanup() {
    local rc=$?
    [ -n "$CONTAINER" ] && { docker rm -fv "$CONTAINER" >/dev/null 2>&1 || rc=1; }
    case $WORK in */legacy-lock-verify.??????) rm -rf -- "$WORK" ;; esac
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
    --label netrock.legacy-lock-verify=1 postgres:18)
pg_password=''
for ((i = 0; i < 60; i++)); do
    docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q && break
    sleep 1
done
docker exec "$CONTAINER" pg_isready -h 127.0.0.1 -U postgres -q || fail 'PostgreSQL did not start'
docker exec "$CONTAINER" mkdir /work
for f in legacy-lock-worklist.sql legacy-lock-reconciliation.sql; do docker cp "$SQLDIR/$f" "$CONTAINER:/work/$f" >/dev/null; done

# Setup helpers stop on error; the files under test get no ON_ERROR_STOP from here.
setup() { docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U postgres -d "$1" "${@:2}"; }
q() { setup "$1" -At -c "$2"; }
RUN_AS=postgres
worklist() { docker exec -i "$CONTAINER" psql -X -q -U "$RUN_AS" -d "$1" -f /work/legacy-lock-worklist.sql; }
# reconcile <db> <decisions file> [psql args...]: output in $WORK/out, exit code in $RC.
reconcile() {
    RC=0
    docker exec -i "$CONTAINER" psql -X -q -U "$RUN_AS" -d "$1" "${@:3}" -f /work/legacy-lock-reconciliation.sql \
        <"$2" >"$WORK/out" 2>&1 || RC=$?
}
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
# rejects <label> <decisions> <expected message> [psql args...]: on a prepared $DB.
rejects() {
    local label=$1 file=$2 expect=$3 before
    before=$(fingerprint "$DB")
    reconcile "$DB" "$file" "${@:4}"
    [ "$RC" != 0 ] || { cat "$WORK/out" >&2; fail "$label: accepted"; }
    grep -qF -- "$expect" "$WORK/out" || { cat "$WORK/out" >&2; fail "$label: expected '$expect'"; }
    [ "$(fingerprint "$DB")" = "$before" ] || fail "$label: database changed"
    echo "ok: rejects $label (exit $RC, unchanged)"
}

step 'Base: upgraded schema, fixture, test accounts, sessions invalidated'
q postgres 'CREATE DATABASE base' >/dev/null
setup base -f - <"$SCHEMA" >/dev/null
setup base -f - <"$HERE/upgrade-fixture.sql"
# 210 and 212 have inactive timestamps (lockout disabled), 211 has an expired lock.
setup base <<'SQL'
INSERT INTO auth."Users" ("Id", "UserName", "NormalizedUserName", "Email", "NormalizedEmail", "EmailConfirmed", "PasswordHash", "SecurityStamp", "ConcurrencyStamp", "HasAvatar", "CreatedAt", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnd", "LockoutEnabled", "AccessFailedCount") VALUES
    ('00000000-0000-4000-8000-000000000210', 'throttled@example.test', 'THROTTLED@EXAMPLE.TEST', 'throttled@example.test', 'THROTTLED@EXAMPLE.TEST', TRUE, 'synthetic-hash-10', 'SECSTAMP10', 'stamp-u10', FALSE, '2025-10-01 00:00:00+00', FALSE, FALSE, date_trunc('second', now()) + interval '1 day 0.123456 second', FALSE, 5),
    ('00000000-0000-4000-8000-000000000211', 'expired@example.test', 'EXPIRED@EXAMPLE.TEST', 'expired@example.test', 'EXPIRED@EXAMPLE.TEST', TRUE, 'synthetic-hash-11', 'SECSTAMP11', 'stamp-u11', FALSE, '2025-10-01 00:00:00+00', FALSE, FALSE, '2025-01-01 00:00:00.5+00', TRUE, 5),
    ('00000000-0000-4000-8000-000000000212', 'disabled@example.test', 'DISABLED@EXAMPLE.TEST', 'disabled@example.test', 'DISABLED@EXAMPLE.TEST', TRUE, 'synthetic-hash-12', 'SECSTAMP12', 'stamp-u12', FALSE, '2025-10-01 00:00:00+00', FALSE, FALSE, '9999-12-31 23:59:59+00', FALSE, 0);
UPDATE auth."RefreshTokens" SET "Invalidated" = TRUE;
UPDATE auth."TwoFactorChallenges" SET "Used" = TRUE;
SQL

step 'Worklist'
worklist base >"$WORK/worklist.csv" || fail 'worklist'
cat "$WORK/worklist.csv"
T210=$(q base "SET TimeZone = 'UTC'; SELECT \"LockoutEnd\"::text FROM auth.\"Users\" WHERE \"Id\" = '00000000-0000-4000-8000-000000000210'")
U=00000000-0000-4000-8000-000000000
[ "$(cat "$WORK/worklist.csv")" = "user_id,lockout_end,decision
${U}207,9999-12-31 23:59:59+00,
${U}210,$T210,
${U}212,9999-12-31 23:59:59+00," ] || fail 'worklist differs from the locked set'
echo "ok: exactly the three locked logins, no expired lock, lossless lockout end ($T210)"

D="$WORK/d"
mkdir "$D"
sed -e "s/^\(${U}207,.*\),\$/\1,administrative/" -e 's/,$/,temporary/' "$WORK/worklist.csv" >"$D/valid.csv"
cat "$D/valid.csv"

step 'Dry run, apply and clean repeat'
fresh
OLD_AUDIT="SELECT md5(string_agg(e::text, ',' ORDER BY e.\"Id\")) FROM audit.\"AuditEvents\" e WHERE e.\"Id\" IN ('${U}701', '${U}702')"
OLD_AUDIT_HASH=$(q "$DB" "$OLD_AUDIT")
BEFORE=$(fingerprint "$DB")
reconcile "$DB" "$D/valid.csv"
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'dry run'; }
grep -q "${U}207 .*administrative.*import" "$WORK/out" || { cat "$WORK/out" >&2; fail 'dry run plan'; }
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'dry run changed the database'
echo 'ok: dry run reports the import and changes nothing'
reconcile "$DB" "$D/valid.csv" -v apply=off
[ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out" && [ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'apply=off'
echo 'ok: apply=off is a dry run'

reconcile "$DB" "$D/valid.csv" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply'; }
AFTER=$(fingerprint "$DB")
CHANGED=$({ diff <(echo "$BEFORE") <(echo "$AFTER") || true; } | sed -n 's/^> //p' | cut -d' ' -f1 | paste -sd' ' -)
[ "$CHANGED" = 'audit.AuditEvents auth.AdministrativeLocks auth.OwnershipRevocations' ] || fail "apply changed: $CHANGED"
[ "$(q "$DB" "SELECT count(*) FROM audit.\"AuditEvents\"")" = 3 ] || fail 'expected one new audit event'
[ "$(q "$DB" "$OLD_AUDIT")" = "$OLD_AUDIT_HASH" ] || fail 'existing audit events changed'
RECEIPT=$(q "$DB" "SELECT l.\"UserId\" || ' ' || e.\"Action\" || ' ' || e.\"TargetEntityType\" || ' ' || (e.\"TargetEntityId\" = l.\"UserId\")
    || ' ' || (e.\"UserId\" IS NULL) || ' ' || (e.\"Metadata\" ->> 'source') || ' ' || (e.\"Metadata\" ->> 'lockoutEnd')
    FROM auth.\"AdministrativeLocks\" l JOIN audit.\"AuditEvents\" e ON e.\"Id\" = l.\"LockId\"")
[ "$RECEIPT" = "${U}207 AdminLockUser User true true legacy-lock-reconciliation v1 9999-12-31 23:59:59+00" ] ||
    fail "unexpected receipt: $RECEIPT"
LOCK_ID=$(q "$DB" 'SELECT "LockId" FROM auth."AdministrativeLocks"')
echo "ok: one lock for 207 with a fresh receipt ($LOCK_ID); only the receipt, active lock and ownership revocation changed"

reconcile "$DB" "$D/valid.csv" -v apply=on
{ [ "$RC" = 0 ] && grep -q "present .*$LOCK_ID" "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'clean repeat'; }
[ "$(fingerprint "$DB")" = "$AFTER" ] || fail 'clean repeat changed the database'
echo 'ok: clean repeat keeps the same lock ID and changes nothing'
APPLIED=$DB

step 'No active lockouts and multiple administrative decisions'
fresh
setup "$DB" -c 'UPDATE auth."Users" SET "LockoutEnd" = NULL'
worklist "$DB" >"$D/empty.csv"
[ "$(cat "$D/empty.csv")" = 'user_id,lockout_end,decision' ] || fail 'expected a header only'
BEFORE_EMPTY=$(fingerprint "$DB")
reconcile "$DB" "$D/empty.csv" -v apply=on
[ "$RC" = 0 ] && grep -q 'applied' "$WORK/out" && [ "$(fingerprint "$DB")" = "$BEFORE_EMPTY" ] ||
    { cat "$WORK/out" >&2; fail 'empty worklist'; }
fresh
setup "$DB" -c "UPDATE auth.\"Users\" SET \"LockoutEnabled\" = true WHERE \"Id\" = '${U}210'"
rejects 'effective throttle must expire before cutover' "$D/valid.csv" 'effective temporary lockout' -v apply=on
sed "s/^\\(${U}210,.*\\),temporary\$/\\1,administrative/" "$D/valid.csv" >"$D/two.csv"
reconcile "$DB" "$D/two.csv" -v apply=on
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'two administrative decisions'; }
[ "$(q "$DB" 'SELECT count(DISTINCT e."Id") FROM auth."AdministrativeLocks" l
    JOIN audit."AuditEvents" e ON l."LockId" = e."Id" AND l."UserId" = e."TargetEntityId"')" = 2 ] ||
    fail 'each administrative decision needs a distinct matching receipt'
echo 'ok: empty worklist unchanged, multiple decisions have distinct receipts'

step 'Failure after inserting the receipt must roll back both writes'
fresh
setup "$DB" -c 'ALTER TABLE auth."AdministrativeLocks" ADD CONSTRAINT reject_insert CHECK (false)'
rejects 'lock insert failure after writing the audit receipt' "$D/valid.csv" 'reject_insert' -v apply=on

step 'Rejected after apply: drift'
grep -v "^${U}210," "$D/valid.csv" | sed "s/administrative/temporary/" >"$D/flipped.csv"
printf '%s,%s,temporary\n' "${U}210" "$T210" >>"$D/flipped.csv"
DB=$APPLIED rejects 'administrative decision changed to temporary' "$D/flipped.csv" 'holds 1 row(s), 0 matching'
fresh
setup "$DB" -c "INSERT INTO auth.\"AdministrativeLocks\" VALUES ('${U}204', '${U}701')"
rejects 'unknown administrative lock row' "$D/valid.csv" 'holds 1 row(s), 0 matching'
q postgres "CREATE DATABASE c_drift TEMPLATE $APPLIED" >/dev/null
DB=c_drift
setup "$DB" -c 'DELETE FROM auth."AdministrativeLocks"'
rejects 'receipt without its lock' "$D/valid.csv" 'receipts from an earlier run exist'

q postgres "CREATE DATABASE c_revocation TEMPLATE $APPLIED" >/dev/null
DB=c_revocation
setup "$DB" -c 'DELETE FROM auth."OwnershipRevocations"'
rejects 'missing ownership revocation on replay' "$D/valid.csv" 'post-check failed' -v apply=on
fresh
setup "$DB" -c 'ALTER TABLE auth."OwnershipRevocations" ADD CONSTRAINT reject_marker CHECK (false)'
rejects 'marker failure rolls back lock and receipt' "$D/valid.csv" 'reject_marker' -v apply=on
fresh
setup "$DB" -c 'ALTER TABLE auth."OwnershipRevocations" ADD COLUMN "Note" text'
rejects 'unexpected ownership revocation shape' "$D/valid.csv" 'does not have the expected shape'

fresh
setup "$DB" -c "INSERT INTO auth.\"OwnershipRevocations\" VALUES ('${U}204', '${U}701')"
rejects 'preexisting ownership marker without a lock' "$D/valid.csv" 'unexpected ownership revocation before import'

step 'Rejected decisions'
fresh; grep -v "^${U}210," "$D/valid.csv" >"$D/missing.csv"
rejects 'incomplete set' "$D/missing.csv" "no decision for locked logins ${U}210"
fresh; { cat "$D/valid.csv"; grep "^${U}210," "$D/valid.csv"; } >"$D/dup.csv"
rejects 'duplicate' "$D/dup.csv" "duplicate decisions for ${U}210"
fresh; sed 's/,temporary$/,Temporary/' "$D/valid.csv" >"$D/case.csv"
rejects 'unknown decision value' "$D/case.csv" 'incomplete or invalid decision rows (data rows 2, 3)'
fresh
rejects 'unfilled worklist' "$WORK/worklist.csv" 'incomplete or invalid decision rows (data rows 1, 2, 3)'
fresh; sed "s/^\(${U}210\),[^,]*,/\1,not a time,/" "$D/valid.csv" >"$D/badtime.csv"
rejects 'unparsable lockout end' "$D/badtime.csv" 'incomplete or invalid decision rows (data rows 2)'
fresh; sed "s/^\(${U}210\),[^,]*,/\1,${T210/123456/123457},/" "$D/valid.csv" >"$D/stale.csv"
rejects 'stale lockout end (one microsecond off)' "$D/stale.csv" "stale decisions (account missing, lockout end changed or expired) for ${U}210"
fresh; { cat "$D/valid.csv"; echo "${U}211,2025-01-01 00:00:00.5+00,temporary"; } >"$D/expired.csv"
rejects 'decision for an expired lock' "$D/expired.csv" "expired) for ${U}211"
fresh; { cat "$D/valid.csv"; echo "${U}299,9999-12-31 23:59:59+00,temporary"; } >"$D/unknown.csv"
rejects 'unknown account' "$D/unknown.csv" "expired) for ${U}299"
fresh; sed 's/^user_id,/userid,/' "$D/valid.csv" >"$D/header.csv"
rejects 'wrong header' "$D/header.csv" 'column name mismatch'
fresh; sed "s/^\(${U}212,.*\),temporary\$/\1,administrative/" "$D/valid.csv" >"$D/disabled.csv"
rejects 'administrative where lockout is disabled' "$D/disabled.csv" "lockout is disabled for ${U}212"
fresh
rejects 'apply other than on or off' "$D/valid.csv" 'apply must be on or off' -v apply=true

step 'Explicit session revocation is atomic with the imported locks'
fresh
setup "$DB" <<'SQL'
UPDATE auth."RefreshTokens" SET "Invalidated" = false, "ExpiredAt" = now() + interval '1 day';
UPDATE auth."TwoFactorChallenges" SET "Used" = false, "ExpiresAt" = now() + interval '1 hour';
INSERT INTO auth."Sessions" ("Id", "UserId", "CreatedAt", "ExpiresAt", "Persistent")
SELECT gen_random_uuid(), "Id", now(), now() + interval '1 day', false FROM auth."Users";
SQL
rejects 'invalid revoke option' "$D/valid.csv" 'revoke_sessions must be on or off' -v apply=on -v revoke_sessions=yes
LIVE=$(fingerprint "$DB")
reconcile "$DB" "$D/valid.csv" -v revoke_sessions=on
[ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out" && [ "$(fingerprint "$DB")" = "$LIVE" ] ||
    { cat "$WORK/out" >&2; fail 'revocation dry run'; }
setup "$DB" -c 'ALTER TABLE auth."AdministrativeLocks" ADD CONSTRAINT reject_insert CHECK (false)'
rejects 'import failure rolls back requested revocation' "$D/valid.csv" 'reject_insert' -v revoke_sessions=on -v apply=on
setup "$DB" -c 'ALTER TABLE auth."AdministrativeLocks" DROP CONSTRAINT reject_insert'
reconcile "$DB" "$D/valid.csv" -v revoke_sessions=on -v apply=on
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'revocation apply'; }
[ "$(q "$DB" 'SELECT (SELECT count(*) FROM auth."RefreshTokens" WHERE NOT "Invalidated")
    + (SELECT count(*) FROM auth."Sessions" WHERE "RevokedAt" IS NULL)
    + (SELECT count(*) FROM auth."TwoFactorChallenges" WHERE NOT "Used")')" = 0 ] || fail 'live credential survived'
REVOKED=$(fingerprint "$DB")
reconcile "$DB" "$D/valid.csv" -v apply=on
[ "$RC" = 0 ] && grep -q 'present' "$WORK/out" && [ "$(fingerprint "$DB")" = "$REVOKED" ] ||
    { cat "$WORK/out" >&2; fail 'revocation replay'; }

step 'Rejected preconditions'
fresh; setup "$DB" -c "UPDATE auth.\"RefreshTokens\" SET \"Invalidated\" = FALSE WHERE \"Id\" = '${U}301'"
rejects 'live refresh token' "$D/valid.csv" 'invalidate every session first'
fresh; setup "$DB" -c "INSERT INTO auth.\"Sessions\" (\"Id\", \"UserId\", \"CreatedAt\", \"ExpiresAt\", \"Persistent\", \"RevokedAt\") VALUES ('${U}391', '${U}201', now() - interval '1 hour', now() + interval '1 day', FALSE, NULL)"
rejects 'live session record' "$D/valid.csv" 'invalidate every session first'
fresh; setup "$DB" -c "UPDATE auth.\"TwoFactorChallenges\" SET \"Used\" = FALSE"
rejects 'pending two-factor challenge' "$D/valid.csv" 'invalidate every session first'
fresh; setup "$DB" -c 'ALTER TABLE auth."AdministrativeLocks" ADD COLUMN "Note" text'
rejects 'unexpected lock table shape' "$D/valid.csv" 'does not have the expected shape'
fresh
fk=$(q "$DB" "SELECT conname FROM pg_constraint WHERE conrelid = 'auth.\"AdministrativeLocks\"'::regclass AND contype = 'f' AND confrelid = 'audit.\"AuditEvents\"'::regclass")
setup "$DB" -c "ALTER TABLE auth.\"AdministrativeLocks\" DROP CONSTRAINT \"$fk\""
rejects 'missing audit receipt foreign key' "$D/valid.csv" 'does not have the expected shape'
fresh
fk=$(q "$DB" "SELECT conname FROM pg_constraint WHERE conrelid = 'auth.\"AdministrativeLocks\"'::regclass AND contype = 'f' AND confrelid = 'auth.\"Users\"'::regclass")
setup "$DB" -c "ALTER TABLE auth.\"AdministrativeLocks\" DROP CONSTRAINT \"$fk\"" \
    -c "ALTER TABLE auth.\"AdministrativeLocks\" ADD FOREIGN KEY (\"UserId\") REFERENCES auth.\"Users\" (\"Id\")"
rejects 'foreign key without cascade' "$D/valid.csv" 'does not have the expected shape'
fresh
docker exec -d "$CONTAINER" psql -X -U postgres -d "$DB" -c 'SELECT pg_sleep(120)'
for ((i = 0; i < 30; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND query LIKE '%pg_sleep(120)%'")" = 1 ] && break
    sleep 0.5
done
rejects 'another client connected' "$D/valid.csv" 'other client connection(s) to this database'
q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND pid <> pg_backend_pid()" >/dev/null

step 'Last platform operator'
# 201 is the only eligible operator. A second, unconfirmed operator does not count.
fresh
setup "$DB" -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = '9999-12-31 23:59:59+00' WHERE \"Id\" = '${U}201'" \
    -c "UPDATE auth.\"Users\" SET \"EmailConfirmed\" = FALSE WHERE \"Id\" = '${U}204'" \
    -c "INSERT INTO auth.\"UserRoles\" VALUES ('${U}204', '${U}101')"
{ cat "$D/valid.csv"; echo "${U}201,9999-12-31 23:59:59+00,administrative"; } >"$D/operator.csv"
rejects 'locking the last eligible operator' "$D/operator.csv" 'would leave no eligible platform operator'
sed 's/^\(.*201,.*\),administrative$/\1,temporary/' "$D/operator.csv" >"$D/operator-temp.csv"
rejects 'sole operator still throttled' "$D/operator-temp.csv" 'effective temporary lockout' -v apply=on
setup "$DB" -c "UPDATE auth.\"Users\" SET \"EmailConfirmed\" = TRUE, \"InvitedAt\" = now() WHERE \"Id\" = '${U}204'"
rejects 'invited operator cannot replace last eligible operator' "$D/operator.csv" 'would leave no eligible platform operator'
setup "$DB" -c "UPDATE auth.\"Users\" SET \"InvitedAt\" = NULL WHERE \"Id\" = '${U}204'" \
    -c "DELETE FROM auth.\"UserRoles\" WHERE \"UserId\" = '${U}204' AND \"RoleId\" = '${U}101'" \
    -c "UPDATE auth.\"Roles\" SET \"GrantsAllPermissions\" = TRUE WHERE \"Id\" = '${U}103'"
rejects 'tenant wildcard cannot replace last eligible operator' "$D/operator.csv" 'would leave no eligible platform operator'
fresh
setup "$DB" -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = '9999-12-31 23:59:59+00' WHERE \"Id\" = '${U}201'" \
    -c "INSERT INTO auth.\"UserRoles\" VALUES ('${U}204', '${U}101')"
rejects 'second operator does not excuse a hidden long lock' "$D/operator-temp.csv" 'effective temporary lockout' -v apply=on
reconcile "$DB" "$D/operator.csv" -v apply=on
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'locking one of two eligible operators'; }
echo 'ok: locking one of two eligible operators is accepted'
fresh
setup "$DB" -c "DELETE FROM auth.\"UserRoles\" WHERE \"RoleId\" = '${U}101'"
rejects 'no eligible operator before upgrade' "$D/valid.csv" 'would leave no eligible platform operator'

step 'As a non-superuser owner, with the application connected as another login'
q postgres 'CREATE ROLE ll_owner LOGIN NOSUPERUSER NOBYPASSRLS' >/dev/null
q postgres 'CREATE ROLE ll_app LOGIN NOSUPERUSER NOBYPASSRLS' >/dev/null
fresh
setup "$DB" <<'SQL'
DO $$
DECLARE t record;
BEGIN
    FOR t IN SELECT schemaname, tablename FROM pg_tables WHERE schemaname IN ('auth', 'audit') LOOP
        EXECUTE format('ALTER TABLE %I.%I OWNER TO ll_owner', t.schemaname, t.tablename);
    END LOOP;
END $$;
GRANT USAGE ON SCHEMA auth, audit TO ll_owner;
SQL
RUN_AS=ll_owner
docker exec -d "$CONTAINER" psql -X -U ll_app -d "$DB" -c 'SELECT pg_sleep(120)'
for ((i = 0; i < 30; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND usename = 'll_app'")" = 1 ] && break
    sleep 0.5
done
[ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND usename = 'll_app'")" = 1 ] ||
    fail 'the application login did not connect'
rejects 'application connected as another login' "$D/valid.csv" 'other client connection(s) to this database'
q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND usename = 'll_app'" >/dev/null
for ((i = 0; i < 30; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND usename = 'll_app'")" = 0 ] && break
    sleep 0.5
done
worklist "$DB" | diff "$WORK/worklist.csv" - || fail 'worklist as the owner'
reconcile "$DB" "$D/valid.csv"
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'dry run as the owner'; }
reconcile "$DB" "$D/valid.csv" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply as the owner'; }
OWNED=$(fingerprint "$DB")
reconcile "$DB" "$D/valid.csv" -v apply=on
[ "$RC" = 0 ] && grep -q 'present' "$WORK/out" && [ "$(fingerprint "$DB")" = "$OWNED" ] ||
    { cat "$WORK/out" >&2; fail 'clean repeat as the owner'; }
echo 'ok: worklist, dry run, apply and clean repeat as the owner'
# Neither the export nor the import may silently omit accounts under a filtering policy.
setup "$DB" -c 'ALTER TABLE auth."Users" ENABLE ROW LEVEL SECURITY' \
    -c 'ALTER TABLE auth."Users" FORCE ROW LEVEL SECURITY'
if worklist "$DB" >"$WORK/out" 2>&1; then fail 'worklist accepted a filtered account table'; fi
grep -q 'row-level security' "$WORK/out" || { cat "$WORK/out" >&2; fail 'expected a row security refusal'; }
rejects 'owner cannot read every account' "$D/valid.csv" 'row-level security'
RUN_AS=postgres

printf '\nPASS: legacy lock reconciliation verified (%s cases)\n' "$CASE"
