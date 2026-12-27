#!/usr/bin/env bash
# Template repo only. Rehearses src/backend/database/offline-operator-recovery.sql on a disposable PostgreSQL 18
# container loaded with an upgraded schema, the populated upgrade fixture and a locked platform operator.
#
#   .claude/skills/init-verify/scripts/operator-recovery-verify.sh [--schema <schema-upgraded.sql>]
#
# --schema  pg_dump --schema-only of an upgraded database, as upgrade-verify.sh --evidence writes it. Without it,
#           this script runs upgrade-verify.sh (unchanged) into its temp dir first.
#
# No dev credentials, no running application, no published port. Every rejected case must fail with its own message
# and leave the database fingerprint unchanged. The SQL is run without -v ON_ERROR_STOP to prove it stops on its own.
set -euo pipefail

HERE=$(cd -P "$(dirname "$0")" && pwd -P)
# shellcheck source=upgrade-rehearsal.sh
source "$HERE/upgrade-rehearsal.sh"
docker cp "$REPO/src/backend/database/offline-operator-recovery.sql" "$CONTAINER:/work/recovery.sql" >/dev/null
RUN_AS=postgres
U=00000000-0000-4000-8000-000000000
TARGET=${U}201
PEER=${U}210
LOCK=${U}751
# recover <db> [psql args...]: the incident's own arguments first. Output in $WORK/out, exit code in $RC.
recover() {
    RC=0
    docker exec -i "$CONTAINER" psql -X -q -U "$RUN_AS" -d "$1" -v target="$TARGET" -v lock_id="$LOCK" \
        -v incident=INC-600 -v actor=oncall.db "${@:2}" -f /work/recovery.sql </dev/null >"$WORK/out" 2>&1 || RC=$?
}
# rejects <label> <expected message> [psql args...]: on a prepared $DB.
rejects() {
    local label=$1 expect=$2 before
    before=$(fingerprint "$DB")
    recover "$DB" "${@:3}"
    [ "$RC" != 0 ] || { cat "$WORK/out" >&2; fail "$label: accepted"; }
    grep -qF -- "$expect" "$WORK/out" || { cat "$WORK/out" >&2; fail "$label: expected '$expect'"; }
    [ "$(fingerprint "$DB")" = "$before" ] || fail "$label: database changed"
    echo "ok: rejects $label (exit $RC, unchanged)"
}
changed() { { diff <(echo "$1") <(echo "$2") || true; } | sed -n 's/^> //p' | cut -d' ' -f1 | paste -sd' ' -; }

step 'Base: upgraded schema, fixture, a second operator who locked 201, a workspace 201 owned'
# State as AdminService.ChangeLockAsync leaves it: lock, receipt and ownership revocation share one ID, the lockout
# is far in the future, the stamp rotated and the target's credentials revoked. 210 is the operator who locked it.
# 201 owns workspace 851 (suspended by a platform action) with approval for an earlier incident 750, and has an
# expired session and token that must stay untouched.
setup base <<SQL
INSERT INTO auth."Users" ("Id", "UserName", "NormalizedUserName", "Email", "NormalizedEmail", "EmailConfirmed", "PasswordHash", "SecurityStamp", "ConcurrencyStamp", "HasAvatar", "CreatedAt", "PhoneNumberConfirmed", "TwoFactorEnabled", "LockoutEnd", "LockoutEnabled", "AccessFailedCount") VALUES
    ('$PEER', 'peer@example.test', 'PEER@EXAMPLE.TEST', 'peer@example.test', 'PEER@EXAMPLE.TEST', TRUE, 'synthetic-hash-10', 'SECSTAMP10', 'stamp-u10', FALSE, '2025-10-01 00:00:00+00', FALSE, TRUE, NULL, TRUE, 0);
INSERT INTO auth."UserRoles" VALUES ('$PEER', '${U}101');
INSERT INTO auth."UserTokens" VALUES ('$TARGET', '[AspNetUserStore]', 'AuthenticatorKey', 'SYNTHETICAUTHKEY1');
UPDATE auth."Users" SET "TwoFactorEnabled" = TRUE WHERE "Id" = '$TARGET';
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt") VALUES
    ('${U}750', '$PEER', 'AdminLockUser', 'User', '$TARGET', NULL, '2026-01-01 00:00:00+00'),
    ('${U}749', '$PEER', 'AdminUnlockUser', 'User', '$TARGET', '{"lockId": "${U}750"}', '2026-01-02 00:00:00+00'),
    ('$LOCK', '$PEER', 'AdminLockUser', 'User', '$TARGET', NULL, now() - interval '1 day');
INSERT INTO auth."AdministrativeLocks" VALUES ('$TARGET', '$LOCK');
INSERT INTO auth."OwnershipRevocations" VALUES ('$TARGET', '$LOCK');
UPDATE auth."Users" SET "LockoutEnd" = now() + interval '100 years', "SecurityStamp" = 'LOCKEDSTAMP', "AccessFailedCount" = 3
WHERE "Id" = '$TARGET';
UPDATE auth."RefreshTokens" SET "Invalidated" = TRUE WHERE "UserId" = '$TARGET';
INSERT INTO auth."Sessions" ("Id", "UserId", "CreatedAt", "ExpiresAt", "Persistent", "RevokedAt") VALUES
    ('${U}391', '$TARGET', now() - interval '2 days', now() + interval '1 day', FALSE, now() - interval '1 day'),
    ('${U}392', '$TARGET', '2025-01-01', '2025-01-02', FALSE, NULL);
INSERT INTO auth."TwoFactorChallenges" ("Id", "Token", "UserId", "CreatedAt", "ExpiresAt", "Used", "RememberMe", "FailedAttempts") VALUES
    ('${U}511', 'synthetic-2fa-challenge-11', '$TARGET', now() - interval '1 day', now() + interval '1 hour', TRUE, FALSE, 0);
INSERT INTO auth."Workspaces" VALUES ('${U}851', 'Synthetic workspace', 'Suspended');
INSERT INTO auth."WorkspaceMemberships" VALUES
    ('${U}851', '${U}861', '$TARGET', TRUE, '${U}750', FALSE),
    ('${U}851', '${U}862', '${U}204', FALSE, NULL, FALSE);
SQL
# Tables the recovery may change, and the rows of 201 it may change within them.
SCOPE="SELECT md5(string_agg(x, E'\\n' ORDER BY x)) FROM (
    SELECT u::text AS x FROM auth.\"Users\" u WHERE u.\"Id\" <> '$TARGET'
    UNION ALL SELECT r::text FROM auth.\"RefreshTokens\" r WHERE r.\"UserId\" <> '$TARGET'
    UNION ALL SELECT s::text FROM auth.\"Sessions\" s WHERE s.\"UserId\" <> '$TARGET'
    UNION ALL SELECT c::text FROM auth.\"TwoFactorChallenges\" c WHERE c.\"UserId\" <> '$TARGET'
    UNION ALL SELECT e::text FROM audit.\"AuditEvents\" e WHERE e.\"Id\" IN ('${U}701', '${U}702', '${U}749', '${U}750', '$LOCK')
    UNION ALL SELECT format('%s %s %s %s %s %s %s', u.\"Id\", u.\"PasswordHash\", u.\"TwoFactorEnabled\", u.\"Email\",
        u.\"EmailConfirmed\", u.\"InvitedAt\", u.\"LockoutEnabled\") FROM auth.\"Users\" u WHERE u.\"Id\" = '$TARGET') z"

step 'Dry run, peer attestation, apply and clean repeat'
fresh
BEFORE=$(fingerprint "$DB")
SCOPE_BEFORE=$(q "$DB" "$SCOPE")
recover "$DB"
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out" && grep -q "outcome .*| recover" "$WORK/out" &&
    grep -q "eligible_peers .*| $PEER" "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'dry run'; }
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'dry run changed the database'
echo 'ok: dry run plans the recovery, lists the eligible peer and changes nothing'
rejects 'apply while an eligible peer exists, without attestation' 'confirm the exact IDs' -v apply=on
rejects 'attestation that does not match the observed peers' 'confirm the exact IDs' -v apply=on -v peers_unavailable="$TARGET"

recover "$DB" -v apply=on -v peers_unavailable="$PEER"
{ [ "$RC" = 0 ] && grep -q 'applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply'; }
AFTER=$(fingerprint "$DB")
CHANGED=$(changed "$BEFORE" "$AFTER")
[ "$CHANGED" = 'audit.AuditEvents auth.AdministrativeLocks auth.Users' ] || fail "apply changed: $CHANGED"
[ "$(q "$DB" "$SCOPE")" = "$SCOPE_BEFORE" ] || fail 'apply changed rows outside the recovered lockout'
STATE=$(q "$DB" "SELECT (\"LockoutEnd\" IS NULL) || ' ' || \"AccessFailedCount\" || ' ' || (\"SecurityStamp\" <> 'LOCKEDSTAMP')
    || ' ' || (\"ConcurrencyStamp\" <> 'stamp-u1') FROM auth.\"Users\" WHERE \"Id\" = '$TARGET'")
[ "$STATE" = 'true 0 true true' ] || fail "unexpected account state: $STATE"
[ "$(q "$DB" "SELECT count(*) FROM auth.\"AdministrativeLocks\"")" = 0 ] || fail 'lock row remains'
[ "$(q "$DB" "SELECT \"LockId\" FROM auth.\"OwnershipRevocations\" WHERE \"UserId\" = '$TARGET'")" = "$LOCK" ] ||
    fail 'ownership revocation changed'
RECEIPT=$(setup "$DB" -At <<SQL
SELECT count(*) FROM audit."AuditEvents"
WHERE "Action" = 'AdminUnlockUser' AND "TargetEntityType" = 'User' AND "TargetEntityId" = '$TARGET'
    AND "UserId" IS NULL AND "Metadata" = '{
        "actor": "oncall.db", "lockId": "$LOCK", "source": "offline-operator-recovery v1",
        "incident": "INC-600", "databaseLogin": "postgres", "databaseRole": "postgres",
        "eligiblePeers": ["$PEER"], "authorityScope": "platform", "peersAttested": true, "revokedCredentials": 0
    }'::jsonb;
SQL
)
[ "$RECEIPT" = 1 ] || fail 'expected exactly one matching receipt'
echo 'ok: lock lifted with one platform audit event; workspace, revocation, credentials, 2FA and password untouched'

recover "$DB"
{ [ "$RC" = 0 ] && grep -q 'already_recovered' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'repeat dry run'; }
recover "$DB" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'already_recovered' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'clean repeat'; }
[ "$(fingerprint "$DB")" = "$AFTER" ] || fail 'clean repeat changed the database'
echo 'ok: clean repeat reports already_recovered and changes nothing'

step 'A later lock is never cleared by a replay of the earlier recovery'
NEXT=${U}752
setup "$DB" <<SQL
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('$NEXT', '$PEER', 'AdminLockUser', 'User', '$TARGET', NULL, now());
INSERT INTO auth."AdministrativeLocks" VALUES ('$TARGET', '$NEXT');
UPDATE auth."OwnershipRevocations" SET "LockId" = '$NEXT' WHERE "UserId" = '$TARGET';
UPDATE auth."Users" SET "LockoutEnd" = now() + interval '100 years' WHERE "Id" = '$TARGET';
SQL
rejects 'replay against a later lock' "has no active administrative lock $LOCK" -v apply=on -v peers_unavailable="$PEER"
setup "$DB" -c "DELETE FROM auth.\"AdministrativeLocks\"" -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = NULL"
rejects 'replay after the later lock was lifted' "has no active administrative lock $LOCK" -v apply=on -v peers_unavailable="$PEER"

step 'Multiple peers require the exact reviewed list'
fresh
setup "$DB" -c "INSERT INTO auth.\"UserRoles\" VALUES ('${U}204', '${U}101')"
recover "$DB"
{ [ "$RC" = 0 ] && grep -q "eligible_peers .*| ${U}204,$PEER" "$WORK/out"; } || fail 'sorted peers'
rejects 'partial list' 'confirm the exact IDs' -v apply=on -v peers_unavailable="$PEER"
rejects 'reordered list' 'confirm the exact IDs' -v apply=on -v peers_unavailable="$PEER,${U}204"
recover "$DB" -v apply=on -v peers_unavailable="${U}204,$PEER"
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'apply with two peers'; }

step 'An operator locked before upgrade can recover without regaining ownership'
fresh
setup "$DB" -c 'DELETE FROM auth."AdministrativeLocks"; DELETE FROM auth."OwnershipRevocations"' \
    -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = NULL WHERE \"Id\" <> '$TARGET'"
setup "$DB" -f /work/legacy-lock-worklist.sql | sed 's/,$/,administrative/' >"$WORK/import.csv"
setup "$DB" -v apply=on -v revoke_sessions=on -f /work/legacy-lock-reconciliation.sql <"$WORK/import.csv"
imported=$(q "$DB" "SELECT \"LockId\" FROM auth.\"AdministrativeLocks\" WHERE \"UserId\" = '$TARGET'")
[ -n "$imported" ] && [ "$imported" != "$LOCK" ] || fail 'expected a newly imported lock'
recover "$DB" -v lock_id="$imported" -v peers_unavailable="$PEER" -v apply=on
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'recovery of imported lock'; }
[ "$(q "$DB" "SELECT \"LockId\" FROM auth.\"OwnershipRevocations\" WHERE \"UserId\" = '$TARGET'")" = "$imported" ] ||
    fail 'imported revocation did not survive recovery'
[ "$(q "$DB" 'SELECT count(*) FROM auth."AdministrativeLocks"')" = 0 ] || fail 'imported lock is still active'

step 'Live credentials are revoked with the change'
fresh
setup "$DB" <<SQL
UPDATE auth."RefreshTokens" SET "Invalidated" = FALSE WHERE "UserId" = '$TARGET';
UPDATE auth."Sessions" SET "RevokedAt" = NULL WHERE "Id" = '${U}391';
UPDATE auth."TwoFactorChallenges" SET "Used" = FALSE WHERE "Id" = '${U}511';
SQL
setup "$DB" -c 'ALTER TABLE audit."AuditEvents" ADD CONSTRAINT reject_insert CHECK ("Action" <> '"'AdminUnlockUser'"') NOT VALID'
rejects 'audit insert failure rolls back the unlock and the revocation' 'reject_insert' -v apply=on -v peers_unavailable="$PEER"
setup "$DB" -c 'ALTER TABLE audit."AuditEvents" DROP CONSTRAINT reject_insert'
recover "$DB" -v apply=on -v peers_unavailable="$PEER"
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'apply with live credentials'; }
LIVE=$(q "$DB" "SELECT (SELECT count(*) FROM auth.\"RefreshTokens\" WHERE \"UserId\" = '$TARGET' AND NOT \"Invalidated\")
    + (SELECT count(*) FROM auth.\"Sessions\" WHERE \"UserId\" = '$TARGET' AND \"RevokedAt\" IS NULL AND \"ExpiresAt\" > now())
    + (SELECT count(*) FROM auth.\"TwoFactorChallenges\" WHERE \"UserId\" = '$TARGET' AND NOT \"Used\")")
[ "$LIVE" = 0 ] || fail 'a live credential survived'
[ "$(q "$DB" "SELECT \"RevokedAt\" IS NULL FROM auth.\"Sessions\" WHERE \"Id\" = '${U}392'")" = t ] || fail 'expired session rewritten'
[ "$(q "$DB" "SELECT \"Metadata\" ->> 'revokedCredentials' FROM audit.\"AuditEvents\" WHERE \"Metadata\" ->> 'source' = 'offline-operator-recovery v1'")" = 3 ] ||
    fail 'revocation count not recorded'
echo 'ok: live refresh token, session and challenge revoked atomically; expired rows untouched'

step 'No eligible peer: no attestation needed'
fresh
# Not peers: 210 unconfirmed, 204 invited, 202 holding a tenant wildcard, 205 an operator under its own lock.
setup "$DB" <<SQL
UPDATE auth."Users" SET "EmailConfirmed" = FALSE WHERE "Id" = '$PEER';
UPDATE auth."Users" SET "InvitedAt" = now() WHERE "Id" = '${U}204';
INSERT INTO auth."UserRoles" VALUES ('${U}204', '${U}101'), ('${U}205', '${U}101');
UPDATE auth."Roles" SET "GrantsAllPermissions" = TRUE WHERE "Id" = '${U}102';
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}753', '$PEER', 'AdminLockUser', 'User', '${U}205', NULL, now());
INSERT INTO auth."AdministrativeLocks" VALUES ('${U}205', '${U}753');
SQL
recover "$DB" -v apply=on
{ [ "$RC" = 0 ] && grep -q "eligible_peers .*| *$" "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'recovery without a peer'; }
[ "$(q "$DB" "SELECT (\"Metadata\" ->> 'peersAttested') = 'false' FROM audit.\"AuditEvents\" WHERE \"Metadata\" ->> 'source' = 'offline-operator-recovery v1'")" = t ] ||
    fail 'unexpected peer attestation'
echo 'ok: unconfirmed, invited, tenant-wildcard and locked accounts are not peers; no attestation needed'

step 'Rejected inputs'
fresh
rejects 'missing target' 'target and lock_id must both be' -v target=
rejects 'missing lock id' 'target and lock_id must both be' -v lock_id=
rejects 'malformed lock id' 'target and lock_id must both be' -v lock_id=not-a-uuid
rejects 'missing incident' 'incident and actor must be short references' -v incident=
rejects 'email as actor' 'incident and actor must be short references' -v actor=someone@example.test
rejects 'incident with spaces' 'incident and actor must be short references' -v 'incident=INC 600'
rejects 'malformed attestation' 'confirm the exact IDs' -v apply=on -v peers_unavailable=all
rejects 'apply other than on or off' 'apply must be on or off' -v apply=true
rejects 'unknown account' "no account ${U}299" -v target=${U}299

step 'Rejected targets'
fresh
rejects 'non-operator target' "${U}204 does not hold a platform operator role" -v target=${U}204
fresh
setup "$DB" -c "DELETE FROM auth.\"UserRoles\" WHERE \"UserId\" = '$TARGET'" \
    -c "UPDATE auth.\"Roles\" SET \"GrantsAllPermissions\" = TRUE WHERE \"Id\" = '${U}103'" \
    -c "INSERT INTO auth.\"UserRoles\" VALUES ('$TARGET', '${U}103')"
rejects 'tenant wildcard role' "$TARGET does not hold a platform operator role"
fresh; setup "$DB" -c "UPDATE auth.\"Users\" SET \"EmailConfirmed\" = FALSE WHERE \"Id\" = '$TARGET'"
rejects 'unconfirmed email' 'unconfirmed email or a pending invitation'
fresh; setup "$DB" -c "UPDATE auth.\"Users\" SET \"InvitedAt\" = now() WHERE \"Id\" = '$TARGET'"
rejects 'pending invitation' 'unconfirmed email or a pending invitation'
fresh; setup "$DB" -c "UPDATE auth.\"Users\" SET \"PasswordHash\" = NULL WHERE \"Id\" = '$TARGET'"
rejects 'no sign-in method' 'has no password or external login'
fresh; setup "$DB" -c "UPDATE auth.\"Users\" SET \"PasswordHash\" = '' WHERE \"Id\" = '$TARGET'"
rejects 'empty password hash without an external login' 'has no password or external login'

step 'Rejected incidents'
fresh
rejects 'wrong lock id' "has no active administrative lock ${U}750" -v lock_id=${U}750
fresh; setup "$DB" -c "DELETE FROM auth.\"AdministrativeLocks\""
rejects 'no active lock' "has no active administrative lock $LOCK"
fresh; setup "$DB" -c "UPDATE audit.\"AuditEvents\" SET \"TargetEntityId\" = '${U}204' WHERE \"Id\" = '$LOCK'"
rejects 'receipt for another account' 'no matching AdminLockUser receipt'
fresh; setup "$DB" -c "UPDATE audit.\"AuditEvents\" SET \"Action\" = 'AdminUnlockUser' WHERE \"Id\" = '$LOCK'"
rejects 'receipt of another action' 'no matching AdminLockUser receipt'
fresh; setup "$DB" -c "UPDATE auth.\"OwnershipRevocations\" SET \"LockId\" = '${U}750' WHERE \"UserId\" = '$TARGET'"
rejects 'ownership revocation for an older incident' "latest ownership revocation of $TARGET is not lock $LOCK"
fresh; setup "$DB" -c "DELETE FROM auth.\"OwnershipRevocations\""
rejects 'no ownership revocation' "latest ownership revocation of $TARGET is not lock $LOCK"
fresh; setup "$DB" -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = now() - interval '1 second' WHERE \"Id\" = '$TARGET'"
recover "$DB" -v apply=on -v peers_unavailable="$PEER"
[ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail 'incident remains authoritative when Identity throttle expires'; }

step 'Rejected preconditions'
fresh
docker exec -d "$CONTAINER" psql -X -U postgres -d "$DB" -c 'SELECT pg_sleep(120)'
for ((i = 0; i < 30; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND query LIKE '%pg_sleep(120)%'")" = 1 ] && break
    sleep 0.5
done
rejects 'another client connected' 'other client connection(s) to this database'
q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND pid <> pg_backend_pid()" >/dev/null

step 'As a non-superuser owner'
q postgres 'CREATE ROLE or_owner LOGIN NOSUPERUSER NOBYPASSRLS' >/dev/null
q postgres 'CREATE ROLE or_other LOGIN NOSUPERUSER NOBYPASSRLS' >/dev/null
fresh
setup "$DB" <<'SQL'
DO $$
DECLARE t record;
BEGIN
    FOR t IN SELECT schemaname, tablename FROM pg_tables WHERE schemaname IN ('auth', 'audit') LOOP
        EXECUTE format('ALTER TABLE %I.%I OWNER TO or_owner', t.schemaname, t.tablename);
    END LOOP;
END $$;
GRANT USAGE ON SCHEMA auth, audit TO or_owner;
SQL
RUN_AS=or_other
rejects 'a login that does not own the tables' 'permission denied'
setup "$DB" -c 'GRANT USAGE ON SCHEMA auth, audit TO or_other' \
    -c 'GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA auth, audit TO or_other'
rejects 'data access alone is insufficient' 'the effective role must be the table owner' -v apply=on -v peers_unavailable="$PEER"
docker exec -d "$CONTAINER" psql -X -U or_other -d "$DB" -c 'SELECT pg_sleep(120)'
for ((i = 0; i < 30; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND usename = 'or_other'")" = 1 ] && break
    sleep 0.5
done
RUN_AS=or_owner
rejects 'hidden client without stats access' 'unidentified connection(s)'
q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND usename = 'or_other'" >/dev/null
# Avoid depending on the timing of autovacuum during the remaining success cases.
q postgres 'GRANT pg_read_all_stats TO or_owner' >/dev/null
recover "$DB"
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'dry run as the owner'; }
q postgres 'ALTER ROLE or_owner NOLOGIN; CREATE ROLE or_maintainer LOGIN NOINHERIT; GRANT or_owner TO or_maintainer' >/dev/null
RUN_AS=or_maintainer
recover "$DB" -c 'SET ROLE or_owner' -v apply=on -v peers_unavailable="$PEER"
{ [ "$RC" = 0 ] && grep -q 'applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply as the owner'; }
[ "$(q "$DB" "SELECT \"Metadata\" ->> 'databaseRole' FROM audit.\"AuditEvents\" WHERE \"Metadata\" ->> 'source' = 'offline-operator-recovery v1'")" = or_owner ] ||
    fail 'database role not recorded'
[ "$(q "$DB" "SELECT \"Metadata\" ->> 'databaseLogin' FROM audit.\"AuditEvents\" WHERE \"Metadata\" ->> 'source' = 'offline-operator-recovery v1'")" = or_maintainer ] ||
    fail 'database login not recorded'
setup "$DB" -c 'ALTER TABLE auth."Users" ENABLE ROW LEVEL SECURITY' -c 'ALTER TABLE auth."Users" FORCE ROW LEVEL SECURITY'
rejects 'row security would filter the account table' 'row-level security' -c 'SET ROLE or_owner'
RUN_AS=postgres
echo 'ok: owner can dry run and apply with its role recorded; other logins and filtered tables are refused'

printf '\nPASS: offline operator recovery verified (%s cases)\n' "$CASE"
