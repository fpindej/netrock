#!/usr/bin/env bash
# Template repo only. Rehearses src/backend/database/workspace-cutover.sql on a disposable PostgreSQL 18 container
# loaded with an upgraded schema and the populated upgrade fixture, owned by a non-superuser owner with the forced
# workspace row security that preparation installs, and a restricted runtime login.
#
#   .claude/skills/init-verify/scripts/workspace-cutover-verify.sh [--schema <schema-upgraded.sql>]
#
# --schema  pg_dump --schema-only of an upgraded database, as upgrade-verify.sh --evidence writes it. Without it,
#           this script runs upgrade-verify.sh (unchanged) into its temp dir first.
#
# No dev credentials, no running application, no published port. The cutover runs as the owner, never as postgres,
# so every read and write meets the forced policies. Every rejected case must fail with its own message, leave the
# data fingerprint unchanged and leave row security forced. The SQL runs without -v ON_ERROR_STOP to prove it stops
# on its own.
set -euo pipefail

HERE=$(cd -P "$(dirname "$0")" && pwd -P)
# shellcheck source=upgrade-rehearsal.sh
source "$HERE/upgrade-rehearsal.sh"
docker cp "$REPO/src/backend/database/workspace-cutover.sql" "$CONTAINER:/work/cutover.sql" >/dev/null
for f in workspace-directory-row-security.sql workspace-audit-row-security.sql workspace-invitation-row-security.sql assistant-workspace-usage-row-security.sql assistant-workspace-policy-row-security.sql assistant-funding-row-security.sql workspace-assistant-history-row-security.sql \
    verify-workspace-directory.sql verify-workspace-audit.sql verify-workspace-invitations.sql verify-assistant-workspace-usage.sql verify-assistant-workspace-policy.sql verify-assistant-funding.sql verify-workspace-assistant-history.sql; do
    docker cp "$REPO/src/backend/database/$f" "$CONTAINER:/work/$f" >/dev/null
done
U=00000000-0000-4000-8000-000000000
NOMINEE=${U}204
RUN_AS=app_owner

step 'Allowlist drift: the SQL allowlist equals RolePermissionPolicy.CutoverGrants'
POLICY_CS="$REPO/src/backend/MyProject.Infrastructure/Identity/Services/RolePermissionPolicy.cs"
PERMISSIONS_CS="$REPO/src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs"
grants=$(sed -n '/CutoverGrants =/,/}/p' "$POLICY_CS" | grep -o 'AppPermissions\.[A-Za-z]*\.[A-Za-z]*' || true)
[ -n "$grants" ] || fail 'cannot find RolePermissionPolicy.CutoverGrants'
expected=$(for g in $grants; do
    cls=$(echo "$g" | cut -d. -f2) field=$(echo "$g" | cut -d. -f3)
    sed -n "/public static class $cls\$/,/^    }/p" "$PERMISSIONS_CS" |
        sed -n "s/.*public const string $field = \"\\([^\"]*\\)\";.*/\\1/p"
done | LC_ALL=C sort | paste -sd, -)
actual=$(sed -n "s/.*allowlist CONSTANT text\[\] := ARRAY\[\(.*\)\];.*/\1/p" "$REPO/src/backend/database/workspace-cutover.sql" |
    tr -d "' " | tr ',' '\n' | LC_ALL=C sort | paste -sd, -)
[ -n "$expected" ] && [ "$expected" = "$actual" ] || fail "allowlist drift: C# '$expected', SQL '$actual'"
separator="', '"
grep -qF "ARRAY['${expected//,/$separator}']" "$REPO/src/backend/database/workspace-cutover.sql" ||
    fail 'the post-check allowlist must match the sorted allowlist'
echo "ok: allowlist $expected"

step 'Base: reconciled lock, non-superuser owner, forced row security, restricted runtime, a stub job table'
# Cluster roles. Local socket connections in the image trust these logins; nothing is published.
q postgres "CREATE ROLE app_owner LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS" >/dev/null
q postgres "CREATE ROLE app_runtime LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOBYPASSRLS" >/dev/null
setup base <<SQL
-- 207 is locked until 9999: legacy lock reconciliation records it as an administrative incident.
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}771', NULL, 'AdminLockUser', 'User', '${U}207', '{"source": "legacy-lock-reconciliation v1"}', '2026-12-01');
INSERT INTO auth."AdministrativeLocks" VALUES ('${U}207', '${U}771');
INSERT INTO auth."OwnershipRevocations" VALUES ('${U}207', '${U}771');
-- A live session, as the legacy build leaves it.
INSERT INTO auth."Sessions" ("Id", "UserId", "CreatedAt", "ExpiresAt", "Persistent", "RevokedAt") VALUES
    ('${U}391', '${U}201', '2025-10-03 08:00:00+00', '2099-10-03 08:00:00+00', FALSE, NULL);
-- The installed job store is not part of the migration; a stub with the state column is enough here.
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
# Match the runtime singleton check before and after the offline transition.
installation_ready() {
    docker exec -i "$CONTAINER" psql -X -q -At -U app_runtime -d "$1" -c 'SELECT count(*) = 1 AND bool_and("Singleton") FROM auth."WorkspaceInstallation"'
}
FORCED="SELECT count(*) FROM pg_class WHERE relrowsecurity AND relforcerowsecurity AND oid IN (
    'auth.\"WorkspaceSupportGrants\"'::regclass, 'auth.\"WorkspaceConversations\"'::regclass, 'auth.\"WorkspaceExchanges\"'::regclass,
    'auth.\"AssistantWorkspaceKeys\"'::regclass, 'auth.\"AssistantFundingUsage\"'::regclass,
    'auth.\"AssistantWorkspacePolicies\"'::regclass, 'auth.\"AssistantWorkspaceUsage\"'::regclass, 'auth.\"Workspaces\"'::regclass, 'auth.\"WorkspaceMemberships\"'::regclass, 'auth.\"WorkspaceRoles\"'::regclass,
    'auth.\"WorkspaceRoleAssignments\"'::regclass, 'auth.\"WorkspaceRolePermissions\"'::regclass,
    'auth.\"WorkspaceOwnerOffers\"'::regclass, 'auth.\"WorkspaceInvitations\"'::regclass, 'audit.\"WorkspaceAuditEvents\"'::regclass)"
POLICIES="SELECT md5(string_agg(format('%s %s %s %s %s', polrelid::regclass, polname, polcmd,
    pg_get_expr(polqual, polrelid), pg_get_expr(polwithcheck, polrelid)), E'\\n' ORDER BY polrelid::regclass::text, polname)) FROM pg_policy"
runtime_verify base
[ "$(q base "$FORCED")" = 15 ] || fail 'base: expected fifteen forced tables'
BASE_POLICIES=$(q base "$POLICIES")
[ "$(installation_ready base)" = f ] || fail 'base: unexpected installation before cutover'
echo 'ok: owner app_owner, fifteen forced tables, runtime verification passes, installation pending'

# cutover <db> [psql args...]: as $RUN_AS. Output in $WORK/out, exit code in $RC.
cutover() {
    RC=0
    docker exec -i "$CONTAINER" psql -X -q -U "$RUN_AS" -d "$1" "${@:2}" -f "${CUTOVER_SCRIPT:-/work/cutover.sql}" </dev/null >"$WORK/out" 2>&1 || RC=$?
}
DECIDE=(-v workspace_name='Acme Operations' -v first_owner="$NOMINEE" -v incident=CHG-828 -v actor=dba.oncall)
# inventory <db>: the fingerprint a decision-free run prints.
inventory() {
    cutover "$1"
    [ "$RC" = 0 ] || { cat "$WORK/out" >&2; fail "inventory on $1"; }
    sed -n 's/^ *inventory *| *\([0-9a-f]\{64\}\) *|.*/\1/p' "$WORK/out"
}
# rejects <label> <expected message> [psql args...]: on $DB, data and row security unchanged.
rejects() {
    local label=$1 expect=$2 before
    before=$(fingerprint "$DB")
    cutover "$DB" "${@:3}"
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
cutover "$DB" "${DECIDE[@]}" -v inventory="$INV"
{ [ "$RC" = 0 ] && grep -q 'dry run, rolled back' "$WORK/out" && grep -q 'outcome *| cut_over' "$WORK/out"; } ||
    { cat "$WORK/out" >&2; fail 'dry run'; }
cp "$WORK/out" "$WORK/plan"
for line in "account *| ${U}201 *| operator" "account *| ${U}206 *| excluded_unverified" "account *| ${U}204 *| member first_owner_nominee" \
    "account *| ${U}207 *| member" "role *| ${U}102 *| copy name=Admin rank=0 grants=roles.view dropped=users.assign_roles,users.manage,users.view" \
    "role *| ${U}104 *| copy name=Support rank=0 grants=assistant.use dropped=users.view,users.view_pii" \
    "role *| ${U}103 *| not copied (no workspace grant)" "role *| ${U}101 *| not copied (platform scope)" \
    "credentials *| revoked *| refresh_tokens=4 sessions=1 two_factor_challenges=1 security_stamps=8 voided_email_links=1 expired_action_approvals=1"; do
    grep -q -- "$line" "$WORK/plan" || { cat "$WORK/plan" >&2; fail "plan lacks: $line"; }
done
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'dry run changed the database'
[ "$(q "$DB" "$FORCED")" = 15 ] || fail 'dry run left row security unforced'
echo 'ok: inventory and full dry run plan the cutover, list treatments, copied and dropped grants, change nothing'

step 'Refusals'
rejects 'apply without decisions' 'apply needs workspace_name' -v apply=on
rejects 'apply without the reviewed inventory' 'apply needs workspace_name' "${DECIDE[@]}" -v apply=on
rejects 'a stale inventory' 'the inventory changed since review' "${DECIDE[@]}" -v inventory="$(printf '0%.0s' {1..64})" -v apply=on
# Simulate a dry run under a narrower grant catalog, with identical source rows and script version.
sed "/allowlist CONSTANT/s/'assistant.premium', //" "$REPO/src/backend/database/workspace-cutover.sql" >"$WORK/narrow.sql"
docker cp "$WORK/narrow.sql" "$CONTAINER:/work/narrow.sql" >/dev/null
old_inventory=$(CUTOVER_SCRIPT=/work/narrow.sql inventory "$DB")
rejects 'a changed grant allowlist' 'the inventory changed since review' "${DECIDE[@]}" -v inventory="$old_inventory" -v apply=on
rejects 'a malformed inventory' 'inventory must be' "${DECIDE[@]}" -v inventory=abc
rejects 'apply other than on or off' 'apply must be on or off' -v apply=yes
rejects 'a platform operator as first owner' 'is a platform operator' "${DECIDE[@]}" -v first_owner="${U}201" -v inventory="$INV"
rejects 'an invited, unconfirmed first owner' 'is not eligible' "${DECIDE[@]}" -v first_owner="${U}206" -v inventory="$INV"
rejects 'an administratively locked first owner' 'is not eligible' "${DECIDE[@]}" -v first_owner="${U}207" -v inventory="$INV"
setup "$DB" -c "UPDATE auth.\"Users\" SET \"PasswordHash\" = '' WHERE \"Id\" = '$NOMINEE'"
rejects 'lost password access since review' 'the inventory changed since review' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
rejects 'a first owner with an empty password hash and no external login' 'is not eligible' "${DECIDE[@]}" -v inventory="$(inventory "$DB")"
fresh
rejects 'an unknown first owner' "no account ${U}299" "${DECIDE[@]}" -v first_owner="${U}299" -v inventory="$INV"
rejects 'two first owners' 'exactly one user ID' "${DECIDE[@]}" -v first_owner="${U}204,${U}202" -v inventory="$INV"
rejects 'a padded workspace name' 'workspace_name must be' "${DECIDE[@]}" -v workspace_name=' Acme' -v inventory="$INV"
rejects 'a long workspace name' 'workspace_name must be' "${DECIDE[@]}" -v workspace_name="$(printf 'w%.0s' {1..129})" -v inventory="$INV"
rejects 'an email as actor' 'short references' "${DECIDE[@]}" -v actor=dba@example.test -v inventory="$INV"
RUN_AS=postgres rejects 'a superuser session' 'not as a superuser'
RUN_AS=app_runtime rejects 'the runtime login' 'permission denied'

# client <login> <label> <expected>: a second session of <login> sleeps in $DB while the cutover runs.
client() {
    docker exec "$CONTAINER" psql -X -q -U "$1" -d "$DB" -c 'SELECT pg_sleep(60)' >/dev/null 2>&1 &
    CLIENT=$!
    for ((i = 0; i < 50; i++)); do
        [ "$(q postgres "SELECT count(*) FROM pg_stat_activity WHERE datname = '$DB' AND query LIKE 'SELECT pg_sleep%'")" = 1 ] && break
        sleep 0.1
    done
    rejects "$2" "$3"
    q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND pid <> pg_backend_pid()" >/dev/null
    wait "$CLIENT" 2>/dev/null || true
}
client app_owner 'another owner session' 'other client connection'
# Without pg_read_all_stats the owner cannot see another role's session type: the API runtime login and a superuser
# both fail closed, with different guidance.
client app_runtime 'a runtime login session' 'unidentified connection'
client postgres 'a superuser session' 'unidentified connection'

docker exec "$CONTAINER" psql -X -q -U postgres -d "$DB" \
    -c 'BEGIN; LOCK TABLE auth."WorkspaceInstallation" IN ACCESS SHARE MODE; SELECT pg_sleep(60)' >/dev/null 2>&1 &
CLIENT=$!
for ((i = 0; i < 50; i++)); do
    [ "$(q postgres "SELECT count(*) FROM pg_locks l JOIN pg_class c ON c.oid = l.relation WHERE c.relname = 'WorkspaceInstallation' AND l.pid <> pg_backend_pid()")" -ge 1 ] && break
    sleep 0.1
done
rejects 'a client holding a table lock' 'could not obtain lock'
q postgres "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '$DB' AND pid <> pg_backend_pid()" >/dev/null
wait "$CLIENT" 2>/dev/null || true

setup "$DB" -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = now() + interval '1 hour' WHERE \"Id\" = '${U}204'"
rejects 'an unreconciled lockout' "unreconciled lockouts for ${U}204" "${DECIDE[@]}"
setup "$DB" -c "UPDATE auth.\"Users\" SET \"LockoutEnd\" = NULL WHERE \"Id\" = '${U}204'"

setup "$DB" <<SQL
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}773', NULL, 'AdminLockUser', 'User', '${U}201', NULL, '2026-12-02');
INSERT INTO auth."AdministrativeLocks" VALUES ('${U}201', '${U}773');
SQL
rejects 'no eligible operator left' 'no confirmed platform operator' "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM auth.\"AdministrativeLocks\" WHERE \"UserId\" = '${U}201'" -c "DELETE FROM audit.\"AuditEvents\" WHERE \"Id\" = '${U}773'"

setup "$DB" -c "INSERT INTO hangfire.job (statename) VALUES ('Scheduled')"
rejects 'a delayed job' 'drain the job queue' "${DECIDE[@]}"
setup "$DB" -c "DELETE FROM hangfire.job WHERE statename = 'Scheduled'"

setup "$DB" -c "UPDATE auth.\"Roles\" SET \"Name\" = 'Équipe' WHERE \"Id\" = '${U}104'"
rejects 'a copied role without a printable ASCII name' "role(s) ${U}104 need a printable ASCII name" "${DECIDE[@]}"
setup "$DB" -c "UPDATE auth.\"Roles\" SET \"Name\" = 'Support' WHERE \"Id\" = '${U}104'"

setup "$DB" -c "UPDATE auth.\"Roles\" SET \"Scope\" = 'Platform' WHERE \"Id\" = '${U}104'"
for claim in platform.users.view platform.users.view_pii platform.users.manage platform.users.assign_roles \
    platform.users.manage_2fa platform.roles.view platform.roles.manage workspaces.manage platform_operators.recover; do
    setup "$DB" -c "INSERT INTO auth.\"RoleClaims\" (\"RoleId\", \"ClaimType\", \"ClaimValue\") VALUES ('${U}104', 'permission', '$claim')"
    rejects "a dormant $claim claim" "newly recognized platform grants on role(s) ${U}104" "${DECIDE[@]}"
    setup "$DB" -c "DELETE FROM auth.\"RoleClaims\" WHERE \"RoleId\" = '${U}104' AND \"ClaimValue\" = '$claim'"
done
setup "$DB" -c "UPDATE auth.\"Roles\" SET \"Scope\" = 'Tenant' WHERE \"Id\" = '${U}104'"

setup "$DB" -c "INSERT INTO auth.\"RoleClaims\" (\"RoleId\", \"ClaimType\", \"ClaimValue\") VALUES ('${U}103', 'permission', 'roles.view')"
rejects 'a grant added after review' 'the inventory changed since review' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
setup "$DB" -c "DELETE FROM auth.\"RoleClaims\" WHERE \"RoleId\" = '${U}103' AND \"ClaimValue\" = 'roles.view'"
[ "$(inventory "$DB")" = "$INV" ] || fail 'inventory did not return to the reviewed value'

setup "$DB" -c 'SET ROLE app_owner' -c 'ALTER TABLE auth."WorkspaceRoles" NO FORCE ROW LEVEL SECURITY'
before=$(fingerprint "$DB")
cutover "$DB" "${DECIDE[@]}" -v inventory="$INV"
{ [ "$RC" != 0 ] && grep -qF 'forced workspace row security is missing' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'unforced table accepted'; }
[ "$(fingerprint "$DB")" = "$before" ] || fail 'unforced table: database changed'
echo 'ok: rejects a table without forced row security (unchanged)'
setup "$DB" -c 'SET ROLE app_owner' -c 'ALTER TABLE auth."WorkspaceRoles" FORCE ROW LEVEL SECURITY'

setup "$DB" -c "INSERT INTO auth.\"Workspaces\" VALUES ('${U}851', 'Stray', 'Pending')"
rejects 'a workspace without an installation record' 'workspace rows exist without an installation record' "${DECIDE[@]}"
setup "$DB" -c "INSERT INTO auth.\"WorkspaceInstallation\" VALUES (true, '${U}851', false)"
rejects 'an installation this file did not write' 'an installation record exists that this file did not write' "${DECIDE[@]}"
setup "$DB" -c 'DELETE FROM auth."WorkspaceInstallation"' -c 'DELETE FROM auth."Workspaces"'

# A failure in the write phase rolls back the revocations with everything else and leaves FORCE in place.
setup "$DB" <<'SQL'
CREATE FUNCTION public.cutover_test_fail() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN RAISE EXCEPTION 'injected write failure'; END $$;
CREATE TRIGGER cutover_test_fail BEFORE INSERT ON auth."WorkspaceOwnerOffers" FOR EACH ROW EXECUTE FUNCTION public.cutover_test_fail();
SQL
rejects 'a failure in the write phase' 'injected write failure' "${DECIDE[@]}" -v inventory="$INV" -v apply=on
setup "$DB" -c 'DROP TRIGGER cutover_test_fail ON auth."WorkspaceOwnerOffers"' -c 'DROP FUNCTION public.cutover_test_fail()'
[ "$(fingerprint "$DB")" = "$BEFORE" ] || fail 'refusal cases left the database different from the start'

step 'Apply'
USERS_KEPT="SELECT md5(string_agg(x, E'\\n' ORDER BY x)) FROM (SELECT format('%s %s %s %s %s %s %s %s %s %s',
    \"Id\", \"Email\", \"EmailConfirmed\", \"PasswordHash\", \"InvitedAt\", \"LockoutEnd\", \"LockoutEnabled\",
    \"AccessFailedCount\", \"TwoFactorEnabled\", \"FirstName\") AS x FROM auth.\"Users\") s"
KEPT_BEFORE=$(q "$DB" "$USERS_KEPT")
cutover "$DB" "${DECIDE[@]}" -v inventory="$INV" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'workspace cutover: applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply'; }
AFTER=$(fingerprint "$DB")
CHANGED=$(changed "$BEFORE" "$AFTER")
EXPECTED='audit.AuditEvents auth.RefreshTokens auth.Sessions auth.TwoFactorChallenges auth.Users auth.WorkspaceInstallation auth.WorkspaceMemberships auth.WorkspaceOwnerOffers auth.WorkspaceRoleAssignments auth.WorkspaceRolePermissions auth.WorkspaceRoles auth.Workspaces public.AssistantActionApprovals'
[ "$CHANGED" = "$EXPECTED" ] || fail "apply changed: $CHANGED"
[ "$(q "$DB" "$USERS_KEPT")" = "$KEPT_BEFORE" ] || fail 'account data other than stamps changed'
TENANT=$(q "$DB" 'SELECT "DefaultWorkspaceId" FROM auth."WorkspaceInstallation" WHERE NOT "Multiple"')
[ -n "$TENANT" ] || fail 'no single-workspace installation'
[ "$(q "$DB" "SELECT \"Name\" || '|' || \"Status\" FROM auth.\"Workspaces\"")" = 'Acme Operations|Pending' ] || fail 'workspace row'
[ "$(q "$DB" "SELECT string_agg(\"UserId\" || ':' || \"Owner\" || ':' || \"Suspended\", ',' ORDER BY \"UserId\") FROM auth.\"WorkspaceMemberships\" WHERE \"TenantId\" = '$TENANT'")" = \
    "${U}202:false:false,${U}203:false:false,${U}204:false:false,${U}205:false:false,${U}207:false:false,${U}208:false:false,${U}209:false:false" ] ||
    fail 'memberships: only verified non-operators, none owner or suspended'
[ "$(q "$DB" "SELECT string_agg(r.\"Name\" || '/' || r.\"NormalizedName\" || '/' || r.\"Rank\" || '/' || p.\"Permission\", ',' ORDER BY r.\"Name\") FROM auth.\"WorkspaceRoles\" r JOIN auth.\"WorkspaceRolePermissions\" p ON p.\"RoleId\" = r.\"Id\"")" = \
    'Admin/ADMIN/0/roles.view,Support/SUPPORT/0/assistant.use' ] || fail 'workspace roles and grants'
[ "$(q "$DB" "SELECT string_agg(m.\"UserId\" || ':' || r.\"Name\", ',' ORDER BY m.\"UserId\") FROM auth.\"WorkspaceRoleAssignments\" a JOIN auth.\"WorkspaceMemberships\" m ON m.\"Id\" = a.\"MembershipId\" JOIN auth.\"WorkspaceRoles\" r ON r.\"Id\" = a.\"RoleId\"")" = \
    "${U}202:Admin,${U}203:Support,${U}208:Admin" ] || fail 'role assignments'
OFFER=$(q "$DB" "SELECT o.\"Id\" FROM auth.\"WorkspaceOwnerOffers\" o JOIN audit.\"AuditEvents\" e ON e.\"Id\" = o.\"Id\"
    WHERE o.\"TenantId\" = '$TENANT' AND o.\"UserId\" = '$NOMINEE' AND o.\"Kind\" = 'FirstOwner' AND o.\"ExpectedRevocationId\" IS NULL
      AND o.\"WorkspaceName\" = 'Acme Operations' AND o.\"ExpiresAt\" = e.\"CreatedAt\" + interval '72 hours'
      AND e.\"Action\" = 'AdminCreateWorkspace' AND e.\"UserId\" IS NULL AND e.\"TargetEntityType\" = 'User' AND e.\"TargetEntityId\" = '$NOMINEE'
      AND e.\"Metadata\" @> '{\"source\": \"workspace-cutover v2\", \"incident\": \"CHG-828\", \"actor\": \"dba.oncall\",
          \"databaseLogin\": \"app_owner\", \"databaseRole\": \"app_owner\", \"inventory\": \"$INV\", \"members\": 7,
          \"excludedUnverified\": 1, \"excludedOperators\": 1, \"roles\": 2, \"assignments\": 3, \"revokedCredentials\": 6, \"voidedEmailLinks\": 1,
          \"authorityScope\": \"platform\"}'::jsonb AND e.\"Metadata\" ->> 'tenantId' = '$TENANT'")
[ -n "$OFFER" ] || fail 'FirstOwner offer with its matching platform receipt'
[ "$(q "$DB" "SELECT count(*) FROM auth.\"Sessions\" WHERE \"RevokedAt\" IS NULL AND \"ExpiresAt\" > now()")$(q "$DB" "SELECT count(*) FROM auth.\"RefreshTokens\" WHERE NOT \"Invalidated\" AND \"ExpiredAt\" > now()")$(q "$DB" "SELECT count(*) FROM auth.\"TwoFactorChallenges\" WHERE NOT \"Used\" AND \"ExpiresAt\" > now()")$(q "$DB" "SELECT string_agg(\"Id\"::text, ',') FROM auth.\"Users\" WHERE \"SecurityStamp\" LIKE 'SECSTAMP%'")" = "000${U}206" ] ||
    fail 'live credentials remain, or a stamp other than that of the invited account without credentials was kept'
[ "$(q "$DB" "$FORCED")" = 15 ] && [ "$(q "$DB" "$POLICIES")" = "$BASE_POLICIES" ] || fail 'row security changed by apply'
echo 'ok: one Pending workspace, single installation, 7 non-owner memberships (unverified account and operator excluded), 2 roles at rank 0 with allowlisted grants, 3 assignments, offer and receipt, credentials revoked, the credential-less invited account keeps its stamp and link, data retained'

step 'Runtime view after apply'
runtime_verify "$DB"
[ "$(installation_ready "$DB")" = t ] || fail 'expected a valid installation after cutover'
RT=$(docker exec -i "$CONTAINER" psql -X -q -At -U app_runtime -d "$DB" <<SQL
SELECT count(*) FROM auth."WorkspaceMemberships";
BEGIN;
SELECT set_config('app.tenant_id', '$TENANT', true);
SELECT count(*) FROM auth."WorkspaceMemberships";
SELECT count(*) FROM auth."WorkspaceOwnerOffers";
ROLLBACK;
BEGIN;
SELECT set_config('app.account_id', '$NOMINEE', true);
SELECT count(*) FROM auth."WorkspaceOwnerOffers";
ROLLBACK;
SQL
)
[ "$(echo "$RT" | grep -v -- '-' | paste -sd' ' -)" = '0 7 0 1' ] || fail "runtime visibility: $RT"
echo 'ok: runtime verification passes, unscoped reads see nothing, the workspace scope sees 7 memberships but no offer, the nominee inbox sees the offer, installation ready'

step 'Clean repeat'
cutover "$DB" "${DECIDE[@]}" -v inventory="$INV"
{ [ "$RC" = 0 ] && grep -q 'outcome *| already_cut_over' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'repeat dry run'; }
cutover "$DB" "${DECIDE[@]}" -v inventory="$INV" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'outcome *| already_cut_over' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'repeat apply'; }
[ "$(fingerprint "$DB")" = "$AFTER" ] || fail 'clean repeat changed the database'
[ "$(q "$DB" "$FORCED")" = 15 ] || fail 'clean repeat left row security unforced'
echo 'ok: clean repeat reports already_cut_over and changes nothing'

step 'A nominee with an earlier, lifted incident is bound to that receipt'
fresh
setup "$DB" <<SQL
INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
VALUES ('${U}772', '${U}201', 'AdminLockUser', 'User', '${U}202', NULL, '2026-11-01');
INSERT INTO auth."OwnershipRevocations" VALUES ('${U}202', '${U}772');
SQL
INV2=$(inventory "$DB")
[ "$INV2" != "$INV" ] || fail 'the revocation must change the inventory'
cutover "$DB" "${DECIDE[@]}" -v first_owner="${U}202" -v inventory="$INV2" -v apply=on
{ [ "$RC" = 0 ] && grep -q 'applied' "$WORK/out"; } || { cat "$WORK/out" >&2; fail 'apply with a revoked nominee'; }
[ "$(q "$DB" "SELECT \"ExpectedRevocationId\" FROM auth.\"WorkspaceOwnerOffers\" WHERE \"UserId\" = '${U}202'")" = "${U}772" ] ||
    fail 'offer must expect the nominee latest ownership revocation'
echo 'ok: the offer expects the latest ownership revocation, as an operator nomination does'

printf '\nPASS: workspace cutover verified\n'
