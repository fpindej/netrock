#!/usr/bin/env bash
# Template repo only. Rehearses src/backend/database/enable-multiple-workspaces.sql on a disposable PostgreSQL 18
# container loaded with an upgraded schema and the populated upgrade fixture, owned by a non-superuser owner with the
# forced workspace row security that preparation installs, and a restricted runtime login.
#
#   .claude/skills/init-verify/scripts/multiple-workspaces-verify.sh [--schema <schema-upgraded.sql>]
#
# --schema  pg_dump --schema-only of an upgraded database, as upgrade-verify.sh --evidence writes it. Without it,
#           this script runs upgrade-verify.sh (unchanged) into its temp dir first.
#
# No dev credentials, no running application, no published port. The workspace cutover runs first, then the first
# owner's acceptance is set up directly in SQL. The transition runs as the owner, never as postgres. Every rejected case
# must fail with its own message, leave the data fingerprint unchanged and leave row security forced. The SQL runs
# without -v ON_ERROR_STOP to prove it stops on its own.
set -euo pipefail

HERE=$(cd -P "$(dirname "$0")" && pwd -P)
# shellcheck source=upgrade-rehearsal.sh
source "$HERE/upgrade-rehearsal.sh"
docker cp "$REPO/src/backend/database/workspace-cutover.sql" "$CONTAINER:/work/cutover.sql" >/dev/null
docker cp "$REPO/src/backend/database/enable-multiple-workspaces.sql" "$CONTAINER:/work/enable.sql" >/dev/null
for f in workspace-directory-row-security.sql workspace-audit-row-security.sql workspace-invitation-row-security.sql assistant-workspace-usage-row-security.sql assistant-workspace-policy-row-security.sql assistant-funding-row-security.sql workspace-assistant-history-row-security.sql \
    verify-workspace-directory.sql verify-workspace-audit.sql verify-workspace-invitations.sql verify-assistant-workspace-usage.sql verify-assistant-workspace-policy.sql verify-assistant-funding.sql verify-workspace-assistant-history.sql; do
    docker cp "$REPO/src/backend/database/$f" "$CONTAINER:/work/$f" >/dev/null
done
U=00000000-0000-4000-8000-000000000
OWNER=${U}204
OPERATOR=${U}201
RUN_AS=app_owner

step 'Base: reconciled lock, non-superuser owner, forced row security, restricted runtime, a stub job table'
q postgres "CREATE ROLE app_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS" >/dev/null
q postgres "CREATE ROLE app_runtime LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS" >/dev/null
setup base <<SQL
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}771', NULL, 'AdminLockUser', 'User', '${U}207', '{"source": "legacy-lock-reconciliation v1"}', '2026-12-01');
INSERT INTO auth."AdministrativeLocks" VALUES ('${U}207', '${U}771');
INSERT INTO auth."OwnershipRevocations" VALUES ('${U}207', '${U}771');
CREATE TABLE hangfire.job (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, statename text);
INSERT INTO hangfire.job (statename) VALUES ('Succeeded'), ('Deleted');
DO \$\$
DECLARE r record;
BEGIN
    FOR r IN SELECT n.nspname, c.relname FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
             WHERE n.nspname IN ('auth', 'audit', 'hangfire', 'public') AND c.relkind = 'r' LOOP
        EXECUTE format('ALTER TABLE %I.%I OWNER TO app_owner', r.nspname, r.relname);
    END LOOP;
END \$\$;
GRANT USAGE ON SCHEMA auth, audit, hangfire TO app_owner;
SQL
for f in workspace-directory-row-security.sql workspace-audit-row-security.sql workspace-invitation-row-security.sql assistant-workspace-usage-row-security.sql assistant-workspace-policy-row-security.sql assistant-funding-row-security.sql workspace-assistant-history-row-security.sql; do
    setup base -c 'SET ROLE app_owner' -f "/work/$f" >/dev/null
done
setup base <<'SQL'
GRANT USAGE ON SCHEMA auth, audit TO app_runtime;
GRANT SELECT ON public."__EFMigrationsHistory" TO app_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON auth."Users", auth."Roles", auth."RoleClaims", auth."UserRoles" TO app_runtime;
GRANT SELECT, INSERT, UPDATE, DELETE ON auth."Workspaces", auth."WorkspaceMemberships", auth."WorkspaceRoles",
    auth."WorkspaceRoleAssignments", auth."WorkspaceRolePermissions", auth."WorkspaceOwnerOffers",
    auth."WorkspaceInvitations", auth."WorkspaceConversations" TO app_runtime;
GRANT SELECT, INSERT, UPDATE ON auth."AssistantWorkspaceUsage", auth."AssistantWorkspacePolicies", auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage" TO app_runtime;
GRANT SELECT, INSERT, UPDATE ("EndedAt", "EndReason", "EndedByUserId") ON auth."WorkspaceSupportGrants" TO app_runtime;
GRANT SELECT ON auth."WorkspaceInstallation" TO app_runtime;
GRANT SELECT, INSERT ON audit."WorkspaceAuditEvents", auth."WorkspaceExchanges" TO app_runtime;
SQL
runtime_verify() {
    local f
    for f in verify-workspace-directory.sql verify-workspace-audit.sql verify-workspace-invitations.sql verify-assistant-workspace-usage.sql verify-assistant-workspace-policy.sql verify-assistant-funding.sql verify-workspace-assistant-history.sql; do
        docker exec -i "$CONTAINER" psql -X -q -v ON_ERROR_STOP=1 -U app_runtime -d "$1" -f "/work/$f" >/dev/null ||
            fail "$f as the runtime login on $1"
    done
}
FORCED="SELECT count(*) FROM pg_class WHERE relrowsecurity AND relforcerowsecurity AND oid IN (
    'auth.\"WorkspaceSupportGrants\"'::regclass, 'auth.\"WorkspaceConversations\"'::regclass, 'auth.\"WorkspaceExchanges\"'::regclass,
    'auth.\"AssistantWorkspaceKeys\"'::regclass, 'auth.\"AssistantFundingUsage\"'::regclass,
    'auth.\"AssistantWorkspacePolicies\"'::regclass, 'auth.\"AssistantWorkspaceUsage\"'::regclass, 'auth.\"Workspaces\"'::regclass, 'auth.\"WorkspaceMemberships\"'::regclass, 'auth.\"WorkspaceRoles\"'::regclass,
    'auth.\"WorkspaceRoleAssignments\"'::regclass, 'auth.\"WorkspaceRolePermissions\"'::regclass,
    'auth.\"WorkspaceOwnerOffers\"'::regclass, 'auth.\"WorkspaceInvitations\"'::regclass, 'audit.\"WorkspaceAuditEvents\"'::regclass)"
POLICIES="SELECT md5(string_agg(format('%s %s %s %s %s', polrelid::regclass, polname, polcmd,
    pg_get_expr(polqual, polrelid), pg_get_expr(polwithcheck, polrelid)), E'\\n' ORDER BY polrelid::regclass::text, polname)) FROM pg_policy"
[ "$(q base "$FORCED")" = 15 ] || fail 'base: expected fifteen forced tables'
BASE_POLICIES=$(q base "$POLICIES")

step 'Activated: workspace cutover applied, first owner accepted, live credentials and an overdue support grant'
docker exec -i "$CONTAINER" psql -X -q -At -U app_owner -d base -f /work/cutover.sql >"$WORK/cutover.out" 2>&1 ||
    { cat "$WORK/cutover.out" >&2; fail 'cutover inventory'; }
CUT_INV=$(sed -n 's/^inventory|\([0-9a-f]\{64\}\)|.*/\1/p' "$WORK/cutover.out")
[ -n "$CUT_INV" ] || { cat "$WORK/cutover.out" >&2; fail 'no cutover inventory'; }
docker exec -i "$CONTAINER" psql -X -q -U app_owner -d base -v workspace_name='Acme Operations' -v first_owner="$OWNER" \
    -v incident=CHG-828 -v actor=dba.oncall -v inventory="$CUT_INV" -v apply=on -f /work/cutover.sql >"$WORK/cutover.out" 2>&1 ||
    { cat "$WORK/cutover.out" >&2; fail 'cutover apply'; }
TENANT=$(q base 'SELECT "DefaultWorkspaceId" FROM auth."WorkspaceInstallation" WHERE NOT "Multiple"')
[ -n "$TENANT" ] || fail 'no single-workspace installation after the cutover'
# Acceptance as the application leaves it: an Active workspace, one unrevoked owner, the offer consumed. Then the
# post-cutover traffic the transition must end: a session with a refresh token, a 2FA challenge, an action approval,
# and a support grant whose 15 minutes passed without anyone closing it.
setup base <<SQL
UPDATE auth."Workspaces" SET "Status" = 'Active' WHERE "Id" = '$TENANT';
UPDATE auth."WorkspaceMemberships" SET "Owner" = true WHERE "TenantId" = '$TENANT' AND "UserId" = '$OWNER';
DELETE FROM auth."WorkspaceOwnerOffers";
INSERT INTO auth."Sessions" ("Id", "UserId", "CreatedAt", "ExpiresAt", "Persistent", "RevokedAt") VALUES
    ('${U}392', '$OWNER', now() - interval '1 hour', now() + interval '7 days', TRUE, NULL),
    ('${U}393', '$OPERATOR', now() - interval '2 hours', now() + interval '7 days', FALSE, NULL);
INSERT INTO auth."RefreshTokens" ("Id", "SessionId", "Token", "CreatedAt", "ExpiredAt", "Used", "UsedAt", "ReissueCount", "Invalidated", "Persistent", "UserId")
VALUES ('${U}305', '${U}392', 'synthetic-token-hash-5', now() - interval '1 hour', now() + interval '7 days', FALSE, NULL, 0, FALSE, TRUE, '$OWNER');
INSERT INTO auth."TwoFactorChallenges" ("Id", "Token", "UserId", "CreatedAt", "ExpiresAt", "Used", "RememberMe", "FailedAttempts")
VALUES ('${U}503', 'synthetic-2fa-challenge-3', '${U}208', now(), now() + interval '5 minutes', FALSE, FALSE, 0);
INSERT INTO public."AssistantActionApprovals" ("Id", "TokenHash", "UserId", "ScopeKind", "TenantId", "Operation", "JobId", "Paused", "ConnectionRevision", "CreatedAt", "ExpiresAt")
VALUES ('${U}932', 'synthetic-approval-hash-2', '$OWNER', 'Tenant', '$TENANT', 'Resume', 'expired-token-cleanup', TRUE, '${U}902', now(), now() + interval '10 minutes');
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}781', '$OPERATOR', 'AdminStartWorkspaceSupport', 'User', '$OPERATOR',
        jsonb_build_object('tenantId', '$TENANT', 'reason', 'SupportRequest', 'authorityScope', 'platform'), now() - interval '1 hour');
INSERT INTO auth."WorkspaceSupportGrants" ("Id", "OperatorUserId", "SessionId", "TenantId", "Reason", "StartedAt", "ExpiresAt")
VALUES ('${U}781', '$OPERATOR', '${U}393', '$TENANT', 'SupportRequest', now() - interval '1 hour', now() - interval '45 minutes');
SQL
q postgres 'CREATE DATABASE activated TEMPLATE base' >/dev/null
fresh() { CASE=$((CASE + 1)); DB="c$CASE"; q postgres "CREATE DATABASE $DB TEMPLATE activated" >/dev/null; }
runtime_verify activated
[ "$(q activated "$FORCED")" = 15 ] && [ "$(q activated "$POLICIES")" = "$BASE_POLICIES" ] || fail 'activated: row security'
echo "ok: workspace $TENANT Active, owner $OWNER, overdue support grant, live credentials, runtime verification passes"

# enable <db> [psql args...]: as $RUN_AS. Output in $WORK/out, exit code in $RC.
enable() {
    RC=0
    docker exec -i "$CONTAINER" psql -X -q -U "$RUN_AS" -d "$1" "${@:2}" -f /work/enable.sql </dev/null >"$WORK/out" 2>&1 || RC=$?
}
DECIDE=(-v default_workspace="$TENANT" -v incident=CHG-827 -v actor=dba.oncall)
inventory() {
    enable "$1"
    [ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail "inventory on $1"; }
    sed -n 's/^ *inventory *| *\([0-9a-f]\{64\}\) *|.*/\1/p' "$WORK/out"
}
rejects() {
    local label=$1 expect=$2 before
    before=$(fingerprint "$DB")
    enable "$DB" "${@:3}"
    [ "$RC" != 0 ] || { cat "$WORK/out" >&2; fail "$label: accepted"; }
    grep -qF -- "$expect" "$WORK/out" || { cat "$WORK/out" >&2; fail "$label: expected '$expect'"; }
    [ "$(fingerprint "$DB")" = "$before" ] || fail "$label: database changed"
    [ "$(q "$DB" "$FORCED")" = 15 ] && [ "$(q "$DB" "$POLICIES")" = "$BASE_POLICIES" ] || fail "$label: row security changed"
    echo "ok: rejects $label (exit $RC, unchanged, still forced)"
}
changed() { { diff <(echo "$1") <(echo "$2") || true; } | sed -n 's/^> //p' | cut -d' ' -f1 | paste -sd' ' -; }

step 'Inventory and dry run change nothing'
fresh
BEFORE=$(fingerprint "$DB")
INV=$(inventory "$DB")
[ -n "$INV" ] || { cat "$WORK/out" >&2; fail 'no inventory printed'; }
grep -q 'outcome *| review' "$WORK/out" || { cat "$WORK/out" >&2; fail 'inventory outcome'; }
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'inventory changed the database'
enable "$DB" "${DECIDE[@]}" -v inventory="$INV"
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out" && grep -q 'outcome *| enable' "$WORK/out"; } ||
    { cat "$WORK/out" >&2; fail 'dry run'; }
for line in "owner *| $OWNER *| recoverable owner" "operator *| $OPERATOR *| eligible platform operator" \
    "default_workspace *| $TENANT" "support_grants *| closed *| expired=1" \
    "credentials *| revoked *| refresh_tokens=1 sessions=2 two_factor_challenges=1 expired_action_approvals=1" \
    "retained *| auth.WorkspaceMemberships *| rows=7" "retained *| public.AssistantConversations (legacy, not converted) *| rows=1"; do
    grep -q -- "$line" "$WORK/out" || { cat "$WORK/out" >&2; fail "plan lacks: $line"; }
done
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'dry run changed the database'
[ "$(q "$DB" "$FORCED")" = 15 ] || fail 'dry run left row security unforced'
echo 'ok: inventory and dry run list owner, operator, closures and revocations, change nothing'

step 'Restore the full pre-transition backup with forced row security'
if docker exec "$CONTAINER" pg_dump -U app_owner -d "$DB" -Fc -f /tmp/owner.dump >"$WORK/owner.log" 2>&1; then
    fail 'owner unexpectedly bypassed forced row security'
fi
grep -q 'row-level security policy' "$WORK/owner.log" || { cat "$WORK/owner.log" >&2; fail 'unexpected owner dump failure'; }
docker exec "$CONTAINER" pg_dump -U postgres -d "$DB" -Fc -f /tmp/before-mode.dump
q postgres 'CREATE DATABASE rollback TEMPLATE template0' >/dev/null
docker exec "$CONTAINER" pg_restore -U postgres -d rollback --exit-on-error /tmp/before-mode.dump
[ "$(fingerprint rollback)" = "$BEFORE" ] || fail 'restore changed table counts or contents'
[ "$(q rollback "$FORCED")" = 15 ] && [ "$(q rollback "$POLICIES")" = "$BASE_POLICIES" ] || fail 'restore changed row security'
[ "$(inventory rollback)" = "$INV" ] || fail 'restored inventory differs'
runtime_verify rollback
echo 'ok: owner dump refused, full restore matches rows, policies, inventory and runtime checks'

step 'An explicitly initialized installation is already enabled'
fresh
setup "$DB" <<'SQL'
UPDATE auth."WorkspaceInstallation" SET "Multiple" = true;
INSERT INTO audit."AuditEvents" ("Id", "Action", "CreatedAt", "Metadata")
SELECT gen_random_uuid(), 'AdminEnableMultipleWorkspaces', CURRENT_TIMESTAMP,
       jsonb_build_object('source', 'database-preparation v1', 'tenantId', "DefaultWorkspaceId",
                          'authorityScope', 'platform', 'databaseLogin', 'app_owner')
FROM auth."WorkspaceInstallation";
SQL
ORIGINAL=$(fingerprint "$DB")
enable "$DB"
{ [ "$RC" = 0 ] && grep -q 'outcome *| already_enabled' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'fresh opt-in receipt'; }
[ "$(fingerprint "$DB")" = "$ORIGINAL" ] || fail 'fresh opt-in inventory changed data'
fresh

step 'Refusals'
rejects 'apply without decisions' 'apply needs default_workspace' -v apply=on
rejects 'apply without the reviewed inventory' 'apply needs default_workspace' "${DECIDE[@]}" -v apply=on
rejects 'apply without an incident' 'apply needs default_workspace' -v default_workspace="$TENANT" -v actor=dba.oncall -v inventory="$INV" -v apply=on
rejects 'a stale inventory' 'the inventory changed since review' "${DECIDE[@]}" -v inventory="$(printf '0%.0s' {1..64})" -v apply=on
rejects 'a malformed inventory' 'inventory must be' "${DECIDE[@]}" -v inventory=abc
rejects 'apply other than on or off' 'apply must be on or off' -v apply=yes
rejects 'a wrong default workspace' "${U}851 is not the current default workspace" "${DECIDE[@]}" -v default_workspace="${U}851" -v inventory="$INV" -v apply=on
rejects 'two default workspaces' 'exactly one workspace ID' "${DECIDE[@]}" -v default_workspace="$TENANT,${U}851" -v inventory="$INV"
rejects 'an email as actor' 'short references' "${DECIDE[@]}" -v actor=dba@example.test -v inventory="$INV"
RUN_AS=postgres rejects 'a superuser session' 'not as a superuser' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
RUN_AS=app_runtime rejects 'the runtime login' 'permission denied' "${DECIDE[@]}" -v inventory="$INV" -v apply=on

client() {
    docker exec "$CONTAINER" psql -X -q -U "$1" -d "$DB" -c 'SELECT pg_sleep(60)' >/dev/null 2>&1 &
    CLIENT=$!
    for ((i = 0; i < 50; i++)); do
        [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND query LIKE 'SELECT pg_sleep%'")" = 1 ] && break
        sleep 0.1
    done
    rejects "$2" "$3" "${DECIDE[@]}" -v inventory="$INV" -v apply=on
    q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND pid <> pg_backend_pid()" >/dev/null
    wait "$CLIENT" 2>/dev/null || true
}
client app_owner 'another owner session' 'other client connection'
client app_runtime 'a runtime login session' 'unidentified connection'

docker exec "$CONTAINER" psql -X -q -U postgres -d "$DB" \
    -c 'BEGIN; LOCK TABLE auth."WorkspaceInstallation" IN ACCESS SHARE MODE; SELECT pg_sleep(60)' >/dev/null 2>&1 &
CLIENT=$!
for ((i = 0; i < 50; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname = 'WorkspaceInstallation' AND l.pid <> pg_backend_pid()")" -ge 1 ] && break
    sleep 0.1
done
rejects 'a client holding a table lock' 'could not obtain lock' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND pid <> pg_backend_pid()" >/dev/null
wait "$CLIENT" 2>/dev/null || true

setup "$DB" -c "INSERT INTO hangfire.job (statename) VALUES ('Scheduled')"
rejects 'a delayed job' 'drain the job queue' "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM hangfire.job WHERE statename = 'Scheduled'"

for status in Pending Suspended; do
    setup "$DB" -c "UPDATE auth.\"Workspaces\" SET \"Status\" = '$status' WHERE \"Id\" = '$TENANT'"
    rejects "a $status default workspace" "the default workspace is $status, not Active" "${DECIDE[@]}"
done
setup "$DB" -c "UPDATE auth.\"Workspaces\" SET \"Status\" = 'Active' WHERE \"Id\" = '$TENANT'"

setup "$DB" -c "UPDATE auth.\"WorkspaceMemberships\" SET \"Suspended\" = true WHERE \"UserId\" = '$OWNER'"
rejects 'a suspended sole owner' 'no recoverable owner' "${DECIDE[@]}"
setup "$DB" -c "UPDATE auth.\"WorkspaceMemberships\" SET \"Suspended\" = false WHERE \"UserId\" = '$OWNER'"
# A later incident revokes the owner's approval, even after unlock.
setup "$DB" <<SQL
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}774', '$OPERATOR', 'AdminLockUser', 'User', '$OWNER', NULL, now());
INSERT INTO auth."OwnershipRevocations" VALUES ('$OWNER', '${U}774');
SQL
rejects 'a sole owner revoked by an incident' 'no recoverable owner' "${DECIDE[@]}"
setup "$DB" -c "INSERT INTO auth.\"AdministrativeLocks\" VALUES ('$OWNER', '${U}774')"
rejects 'an administratively locked sole owner' 'no recoverable owner' "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM auth.\"AdministrativeLocks\" WHERE \"UserId\" = '$OWNER'" -c "DELETE FROM auth.\"OwnershipRevocations\" WHERE \"UserId\" = '$OWNER'" \
    -c "DELETE FROM audit.\"AuditEvents\" WHERE \"Id\" = '${U}774'"

setup "$DB" <<SQL
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}773', NULL, 'AdminLockUser', 'User', '$OPERATOR', NULL, now());
INSERT INTO auth."AdministrativeLocks" VALUES ('$OPERATOR', '${U}773');
SQL
rejects 'no eligible operator left' 'no confirmed platform operator' "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM auth.\"AdministrativeLocks\" WHERE \"UserId\" = '$OPERATOR'" -c "DELETE FROM audit.\"AuditEvents\" WHERE \"Id\" = '${U}773'"

# One open grant per operator: set the overdue grant aside while a live one is open.
setup "$DB" <<SQL
UPDATE auth."WorkspaceSupportGrants" SET "EndedAt" = now(), "EndReason" = 'Expired' WHERE "Id" = '${U}781';
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}782', '$OPERATOR', 'AdminStartWorkspaceSupport', 'User', '$OPERATOR', NULL, now());
INSERT INTO auth."WorkspaceSupportGrants" ("Id", "OperatorUserId", "SessionId", "TenantId", "Reason", "StartedAt", "ExpiresAt")
VALUES ('${U}782', '$OPERATOR', '${U}393', '$TENANT', 'SecurityIncident', now(), now() + interval '15 minutes');
SQL
rejects 'an unexpired support grant' "open support grant(s) ${U}782" "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM auth.\"WorkspaceSupportGrants\" WHERE \"Id\" = '${U}782'" -c "DELETE FROM audit.\"AuditEvents\" WHERE \"Id\" = '${U}782'" \
    -c "UPDATE auth.\"WorkspaceSupportGrants\" SET \"EndedAt\" = NULL, \"EndReason\" = NULL WHERE \"Id\" = '${U}781'"

setup "$DB" -c "INSERT INTO auth.\"Workspaces\" VALUES ('${U}851', 'Stray', 'Pending')"
rejects 'a second workspace' 'rows exist for a workspace other than the default' "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM auth.\"Workspaces\" WHERE \"Id\" = '${U}851'"

setup "$DB" -c "UPDATE auth.\"WorkspaceMemberships\" SET \"Suspended\" = true WHERE \"UserId\" = '${U}205'"
rejects 'a membership changed after review' 'the inventory changed since review' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
setup "$DB" -c "UPDATE auth.\"WorkspaceMemberships\" SET \"Suspended\" = false WHERE \"UserId\" = '${U}205'"
[ "$(inventory "$DB")" = "$INV" ] || fail 'inventory did not return to the reviewed value'

setup "$DB" -c 'SET ROLE app_owner' -c 'ALTER TABLE auth."WorkspaceMemberships" NO FORCE ROW LEVEL SECURITY'
before=$(fingerprint "$DB")
enable "$DB" "${DECIDE[@]}" -v inventory="$INV"
{ [ "$RC" != 0 ] && grep -qF 'forced workspace row security is missing' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'unforced table accepted'; }
[ "$(fingerprint "$DB")" = "$before" ] || fail 'unforced table: database changed'
echo 'ok: rejects a table without forced row security (unchanged)'
setup "$DB" -c 'SET ROLE app_owner' -c 'ALTER TABLE auth."WorkspaceMemberships" FORCE ROW LEVEL SECURITY'

setup "$DB" -c 'DELETE FROM auth."WorkspaceInstallation"'
rejects 'a database before the cutover' 'no installation record' "${DECIDE[@]}"
setup "$DB" -c "INSERT INTO auth.\"WorkspaceInstallation\" VALUES (true, '$TENANT', false)"

setup "$DB" -c 'UPDATE auth."WorkspaceInstallation" SET "Multiple" = true'
rejects 'multiple workspaces enabled without a receipt' 'enabled without a matching' "${DECIDE[@]}"
setup "$DB" -c 'UPDATE auth."WorkspaceInstallation" SET "Multiple" = false'

# A failure in the write phase rolls back the revocations and the closed grant with everything else.
setup "$DB" <<'SQL'
CREATE FUNCTION public.enable_test_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected write failure'; END $$;
CREATE TRIGGER enable_test_fail BEFORE UPDATE ON auth."WorkspaceInstallation" FOR EACH ROW EXECUTE FUNCTION public.enable_test_fail();
SQL
rejects 'a failure in the write phase' 'injected write failure' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
setup "$DB" -c 'DROP TRIGGER enable_test_fail ON auth."WorkspaceInstallation"' -c 'DROP FUNCTION public.enable_test_fail()'
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'refusal cases left the database different from the start'

step 'Apply'
enable "$DB" "${DECIDE[@]}" -v inventory="$INV" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'enable multiple workspaces: applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply'; }
AFTER=$(fingerprint "$DB")
CHANGED=$(changed "$BEFORE" "$AFTER")
EXPECTED='audit.AuditEvents auth.RefreshTokens auth.Sessions auth.TwoFactorChallenges auth.WorkspaceInstallation auth.WorkspaceSupportGrants public.AssistantActionApprovals'
[ "$CHANGED" = "$EXPECTED" ] || fail "apply changed: $CHANGED"
[ "$(q "$DB" 'SELECT "DefaultWorkspaceId" || '"'|'"' || "Multiple" FROM auth."WorkspaceInstallation"')" = "$TENANT|true" ] || fail 'installation'
[ "$(q "$DB" "SELECT \"EndReason\" || '|' || (\"EndedByUserId\" IS NULL) FROM auth.\"WorkspaceSupportGrants\" WHERE \"Id\" = '${U}781'")" = 'Expired|true' ] ||
    fail 'overdue grant closed as Expired without an actor'
[ "$(q "$DB" "SELECT count(*) FROM audit.\"AuditEvents\" WHERE \"Action\" = 'ExpireWorkspaceSupport' AND \"UserId\" IS NULL
    AND \"TargetEntityType\" = 'User' AND \"TargetEntityId\" = '$OPERATOR'
    AND \"Metadata\" = jsonb_build_object('tenantId', '$TENANT', 'grantId', '${U}781', 'authorityScope', 'platform')")" = 1 ] ||
    fail 'ExpireWorkspaceSupport receipt'
[ "$(q "$DB" "SELECT count(*) FROM audit.\"AuditEvents\" WHERE \"Action\" = 'AdminEnableMultipleWorkspaces' AND \"UserId\" IS NULL
    AND \"Metadata\" @> '{\"source\": \"enable-multiple-workspaces v1\", \"incident\": \"CHG-827\", \"actor\": \"dba.oncall\",
        \"databaseLogin\": \"app_owner\", \"databaseRole\": \"app_owner\", \"inventory\": \"$INV\", \"closedSupportGrants\": 1,
        \"revokedCredentials\": 4, \"expiredActionApprovals\": 1, \"authorityScope\": \"platform\"}'::jsonb
    AND \"Metadata\" ->> 'tenantId' = '$TENANT'")" = 1 ] || fail 'transition receipt'
[ "$(q "$DB" "SELECT count(*) FROM auth.\"Sessions\" WHERE \"RevokedAt\" IS NULL AND \"ExpiresAt\" > now()")$(q "$DB" "SELECT count(*) FROM auth.\"RefreshTokens\" WHERE NOT \"Invalidated\" AND \"ExpiredAt\" > now()")$(q "$DB" "SELECT count(*) FROM auth.\"TwoFactorChallenges\" WHERE NOT \"Used\" AND \"ExpiresAt\" > now()")$(q "$DB" "SELECT count(*) FROM public.\"AssistantActionApprovals\" WHERE \"ExpiresAt\" > now()")" = 0000 ] ||
    fail 'live credentials or approvals remain'
[ "$(q "$DB" "SELECT count(*) FROM auth.\"EmailTokens\" WHERE NOT \"Used\" AND \"ExpiresAt\" > now()")" = "$(q activated "SELECT count(*) FROM auth.\"EmailTokens\" WHERE NOT \"Used\" AND \"ExpiresAt\" > now()")" ] ||
    fail 'pending email links changed'
[ "$(q "$DB" "$FORCED")" = 15 ] && [ "$(q "$DB" "$POLICIES")" = "$BASE_POLICIES" ] || fail 'row security changed by apply'
echo 'ok: Multiple = true for the same default, overdue grant closed with its receipt, transition receipt, credentials revoked, directory, stamps and email links unchanged'

step 'Runtime view after apply'
runtime_verify "$DB"
RT=$(docker exec -i "$CONTAINER" psql -X -q -At -U app_runtime -d "$DB" <<SQL
SELECT "Multiple" FROM auth."WorkspaceInstallation";
BEGIN;
SELECT set_config('app.tenant_id', '$TENANT', true);
SELECT count(*) FROM auth."WorkspaceMemberships";
ROLLBACK;
SQL
)
[ "$(echo "$RT" | grep -v -- '-' | paste -sd' ' -)" = 't 7' ] || fail "runtime visibility: $RT"
RC=0
docker exec -i "$CONTAINER" psql -X -q -U app_runtime -d "$DB" -c 'UPDATE auth."WorkspaceInstallation" SET "Multiple" = false' >"$WORK/out" 2>&1 || RC=$?
{ [ "$RC" != 0 ] && grep -q 'permission denied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'the runtime login changed the installation'; }
echo 'ok: runtime verification passes, the runtime reads Multiple = true and the same 7 memberships, and cannot change the mode'

step 'Clean repeat'
enable "$DB" "${DECIDE[@]}" -v inventory="$INV"
{ [ "$RC" = 0 ] && grep -q 'outcome *| already_enabled' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'repeat dry run'; }
enable "$DB" "${DECIDE[@]}" -v inventory="$INV" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'outcome *| already_enabled' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'repeat apply'; }
setup "$DB" -c "INSERT INTO auth.\"Sessions\" (\"Id\", \"UserId\", \"CreatedAt\", \"ExpiresAt\", \"Persistent\", \"RevokedAt\") VALUES ('${U}394', '$OWNER', now(), now() + interval '1 day', FALSE, NULL)"
AFTER=$(fingerprint "$DB")
RC=0
docker exec -i "$CONTAINER" psql -X -q -U app_owner -d "$DB" -f /work/cutover.sql >"$WORK/out" 2>&1 || RC=$?
{ [ "$RC" != 0 ] && grep -q 'multiple workspaces are already enabled' "$WORK/out"; } ||
    { cat "$WORK/out" >&2; fail 'legacy cutover after activation'; }
[ "$(fingerprint "$DB")" = "$AFTER" ] || fail 'legacy cutover changed a multiple-workspace installation'
echo 'ok: legacy cutover refused after activation, no restore required'
enable "$DB" -v apply=on -v default_workspace="$TENANT" -v incident=CHG-829 -v actor=dba.oncall -v inventory="$INV"
{ [ "$RC" = 0 ] && grep -q 'outcome *| already_enabled' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'repeat apply after new sign-in'; }
[ "$(fingerprint "$DB")" = "$AFTER" ] || fail 'clean repeat changed the database (a new session must survive)'
rejects 'a repeat with another default workspace' 'is not the current default workspace' "${DECIDE[@]}" -v default_workspace="${U}851"
[ "$(q "$DB" "$FORCED")" = 15 ] || fail 'clean repeat left row security unforced'
echo 'ok: clean repeat reports already_enabled and changes nothing, not even sessions opened after the transition'

printf '\nPASS: multiple workspaces transition verified\n'
