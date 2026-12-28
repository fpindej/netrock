-- Workspace cutover, version 1. Stop all application instances and workers and verify a restorable backup before applying.
--
-- Moves an upgraded single-installation v2.6.3 database into the workspace directory: one Pending default workspace,
-- a WorkspaceInstallation record with Multiple = false, a non-owner membership for verified accounts without pending
-- invitations except platform operators, workspace copies of tenant roles limited to the workspace allowlist, and one FirstOwner offer
-- to a named, verified account. Nobody becomes an owner here: the nominee accepts in the application. Run it once,
-- offline, after database preparation and legacy lock reconciliation, as the owner of the application tables,
-- connected directly (no pooler). Dry run by default; apply=on commits:
--
--     psql -X -q -v ON_ERROR_STOP=1 -f workspace-cutover.sql                                  (inventory only)
--     psql -X -q -v ON_ERROR_STOP=1 -v workspace_name=<name> -v first_owner=<user id> \
--         -v incident=<ticket> -v actor=<handle> -v inventory=<fingerprint> -f workspace-cutover.sql     (dry run)
--     ... -v apply=on -f workspace-cutover.sql                                                    (apply)
--
-- The inventory fingerprint is a SHA-256 over the grant allowlist and every account's sign-in, invitation, lock and operator state, every
-- role with its permission claims and every role assignment, read after the locks. Apply needs the exact value a dry
-- run printed, so the decisions stay bound to the reviewed state. incident and actor are short references for the
-- receipt (letters, digits and . _ : # / -, at most 64 characters); never an email, name or secret.
--
-- Account treatment, decided by the stored state, never by a role name:
--   operator   holds a platform-scope role that grants all permissions. No membership, no copied grant. Platform
--              role membership grants no workspace access; an owner can invite them later.
--   member     confirmed email and no pending invitation: an unsuspended non-owner membership, including accounts
--              under an administrative lock (the lock is account-wide and admission already refuses it).
--   excluded_unverified  no membership or copied grant. Invite after verification.
-- Tenant-scope roles that store at least one allowlisted workspace permission are copied at rank 0 with only those
-- permissions; the plan lists every dropped grant. Platform roles and the wildcard are never copied.
--
-- Everything runs in one serializable transaction that rolls back unless every check passes and apply is on. It
-- takes every lock with NOWAIT and refuses other clients of this database, before the changes and again just before
-- COMMIT. It requires the forced row security that preparation installs. Row security stays forced for every write:
-- the read phase lifts FORCE only while this transaction holds ACCESS EXCLUSIVE locks on those tables, restores it
-- before writing, writes under the production policies and compares the row security state with the starting state
-- before COMMIT. It revokes every live refresh token, session and two-factor challenge and rotates the security stamp
-- of every account that can sign in, so no credential issued before the cutover validates; that also voids those
-- accounts' pending reset and verification links. It refuses when no eligible platform operator would remain to reissue
-- an expired offer. It expires pending assistant action approvals and preserves conversations, provider credentials,
-- files and jobs. It never creates database roles or grants database privileges. Running it again
-- in single-workspace mode reports already_cut_over and changes nothing. Multiple mode refuses this script.
-- Roll back by restoring the pre-cutover backup with its matching application version.

\set ON_ERROR_STOP on
\if :{?apply}
\else
\set apply off
\endif
\if :{?workspace_name}
\else
\set workspace_name ''
\endif
\if :{?first_owner}
\else
\set first_owner ''
\endif
\if :{?inventory}
\else
\set inventory ''
\endif
\if :{?incident}
\else
\set incident ''
\endif
\if :{?actor}
\else
\set actor ''
\endif
BEGIN ISOLATION LEVEL SERIALIZABLE;
SET LOCAL workspace_cutover.apply = :'apply';
SET LOCAL workspace_cutover.workspace_name = :'workspace_name';
SET LOCAL workspace_cutover.first_owner = :'first_owner';
SET LOCAL workspace_cutover.inventory = :'inventory';
SET LOCAL workspace_cutover.incident = :'incident';
SET LOCAL workspace_cutover.actor = :'actor';
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';
SET LOCAL TimeZone = 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
-- Fail instead of silently reading filtered rows. Lifted per phase below.
SET LOCAL row_security = off;

-- The operator gate first, as every operator change takes it, then everything read or written. An offline run never
-- queues behind a writer: a held lock means a client is still there.
LOCK TABLE auth."AdministrativeLocks" IN EXCLUSIVE MODE NOWAIT;
LOCK TABLE auth."OwnershipRevocations", auth."Users", auth."Roles", auth."RoleClaims", auth."UserRoles",
    auth."UserLogins", auth."EmailTokens", auth."RefreshTokens", auth."Sessions", auth."TwoFactorChallenges", public."AssistantActionApprovals", audit."AuditEvents"
    IN SHARE ROW EXCLUSIVE MODE NOWAIT;
LOCK TABLE auth."WorkspaceSupportGrants", auth."WorkspaceInstallation", auth."Workspaces", auth."WorkspaceMemberships", auth."WorkspaceRoles",
    auth."WorkspaceRoleAssignments", auth."WorkspaceRolePermissions", auth."WorkspaceOwnerOffers",
    auth."WorkspaceInvitations", auth."AssistantWorkspaceUsage", auth."AssistantWorkspacePolicies", auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage",
    auth."WorkspaceConversations", auth."WorkspaceExchanges", audit."WorkspaceAuditEvents" IN ACCESS EXCLUSIVE MODE NOWAIT;

CREATE TEMP TABLE cutover_state (outcome text NOT NULL, fingerprint text NOT NULL, tenant_id uuid, offer_id uuid,
    nominee uuid, revocation uuid, expires_at timestamptz, row_security text NOT NULL) ON COMMIT DROP;
CREATE TEMP TABLE cutover_accounts (user_id uuid PRIMARY KEY, treatment text NOT NULL, membership_id uuid)
    ON COMMIT DROP;
CREATE TEMP TABLE cutover_roles (role_id uuid PRIMARY KEY, name text NOT NULL, normalized text NOT NULL,
    copied text[] NOT NULL, dropped text[] NOT NULL, workspace_role_id uuid) ON COMMIT DROP;
CREATE TEMP TABLE cutover_plan (step int GENERATED ALWAYS AS IDENTITY, kind text NOT NULL, subject text NOT NULL,
    detail text NOT NULL) ON COMMIT DROP;

-- Other clients of this database. The statistics snapshot is cleared first, or a second call in the same
-- transaction would return the first answer. Unidentified sessions fail closed.
CREATE FUNCTION pg_temp.cutover_check_clients() RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    others bigint;
    hidden bigint;
BEGIN
    PERFORM pg_catalog.pg_stat_clear_snapshot();
    SELECT count(*) FILTER (WHERE backend_type = 'client backend'), count(*) FILTER (WHERE backend_type IS NULL)
    INTO others, hidden
    FROM pg_catalog.pg_stat_activity
    WHERE datname = pg_catalog.current_database() AND pid <> pg_catalog.pg_backend_pid()
      AND leader_pid IS DISTINCT FROM pg_catalog.pg_backend_pid();
    IF others > 0 THEN
        RAISE EXCEPTION 'workspace cutover: % other client connection(s) to this database; stop every application instance, worker and tool first.',
            others USING ERRCODE = 'object_in_use';
    END IF;
    IF hidden > 0 THEN
        RAISE EXCEPTION 'workspace cutover: % unidentified connection(s); check for clients or background workers, then retry.',
            hidden USING ERRCODE = 'object_in_use';
    END IF;
END
$$;

-- The workspace tables under forced row security.
CREATE FUNCTION pg_temp.cutover_secured() RETURNS regclass[] LANGUAGE sql STABLE AS $$
    SELECT ARRAY['auth."WorkspaceSupportGrants"'::regclass, 'auth."Workspaces"'::regclass, 'auth."WorkspaceMemberships"'::regclass,
        'auth."WorkspaceRoles"'::regclass, 'auth."WorkspaceRoleAssignments"'::regclass,
        'auth."WorkspaceRolePermissions"'::regclass, 'auth."WorkspaceOwnerOffers"'::regclass,
        'auth."WorkspaceInvitations"'::regclass, 'auth."AssistantWorkspaceUsage"'::regclass,
        'auth."AssistantWorkspacePolicies"'::regclass,
        'auth."AssistantWorkspaceKeys"'::regclass, 'auth."AssistantFundingUsage"'::regclass,
        'auth."WorkspaceConversations"'::regclass, 'auth."WorkspaceExchanges"'::regclass, 'audit."WorkspaceAuditEvents"'::regclass]
$$;

-- Row security of the workspace tables: flags, and every policy with its definition and version marker.
CREATE FUNCTION pg_temp.cutover_row_security() RETURNS text LANGUAGE sql AS $$
    SELECT string_agg(x, E'\n' ORDER BY x) FROM (
        SELECT pg_catalog.format('table %s rls=%s force=%s', c.oid::regclass, c.relrowsecurity, c.relforcerowsecurity) AS x
        FROM pg_catalog.pg_class c WHERE c.oid = ANY (pg_temp.cutover_secured())
        UNION ALL
        SELECT pg_catalog.format('policy %s %s cmd=%s permissive=%s roles=%s using=%s check=%s marker=%s',
            p.polrelid::regclass, p.polname, p.polcmd, p.polpermissive, p.polroles::text,
            pg_catalog.pg_get_expr(p.polqual, p.polrelid), pg_catalog.pg_get_expr(p.polwithcheck, p.polrelid),
            pg_catalog.obj_description(p.oid, 'pg_policy'))
        FROM pg_catalog.pg_policy p WHERE p.polrelid = ANY (pg_temp.cutover_secured())) s
$$;

CREATE FUNCTION pg_temp.cutover_set_force(forced boolean) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    t regclass;
BEGIN
    FOREACH t IN ARRAY pg_temp.cutover_secured() LOOP
        CONTINUE WHEN t IN ('auth."AssistantWorkspaceUsage"'::regclass, 'auth."AssistantWorkspacePolicies"'::regclass,
            'auth."AssistantWorkspaceKeys"'::regclass, 'auth."AssistantFundingUsage"'::regclass,
            'auth."WorkspaceConversations"'::regclass, 'auth."WorkspaceExchanges"'::regclass);
        EXECUTE pg_catalog.format('ALTER TABLE %s %s ROW LEVEL SECURITY', t, CASE WHEN forced THEN 'FORCE' ELSE 'NO FORCE' END);
    END LOOP;
END
$$;

-- Phase 1: checks and inventory. FORCE is lifted only inside this locked transaction so the owner can see every row.
DO $$
DECLARE
    marker CONSTANT text := 'workspace-cutover v2';
    reference CONSTANT text := '^[A-Za-z0-9][A-Za-z0-9._:#/-]{0,63}$';
    -- Legacy workspace grants, RolePermissionPolicy.CutoverGrants. Delegation is never imported. The verify script fails when they differ.
    allowlist CONSTANT text[] := ARRAY['assistant.history', 'assistant.personal_keys', 'assistant.premium', 'assistant.restricted', 'assistant.use', 'roles.view'];
    t CONSTANT timestamptz := pg_catalog.transaction_timestamp();
    apply_value CONSTANT text := pg_catalog.current_setting('workspace_cutover.apply');
    name_value CONSTANT text := pg_catalog.current_setting('workspace_cutover.workspace_name');
    owner_text CONSTANT text := pg_catalog.current_setting('workspace_cutover.first_owner');
    given_inventory CONSTANT text := pg_catalog.current_setting('workspace_cutover.inventory');
    incident CONSTANT text := pg_catalog.current_setting('workspace_cutover.incident');
    actor CONSTANT text := pg_catalog.current_setting('workspace_cutover.actor');
    decided boolean;
    security_before text;
    fp text;
    installed record;
    nominee uuid;
    n record;
    ids text;
    hangfire_pending bigint := 0;
BEGIN
    IF apply_value NOT IN ('on', 'off') THEN
        RAISE EXCEPTION 'workspace cutover: apply must be on or off.' USING ERRCODE = 'invalid_parameter_value';
    END IF;
    PERFORM pg_temp.cutover_check_clients();

    -- The policies must bind this session, so neither a superuser nor a bypassing role may run it. After an authorized
    -- SET ROLE the effective role must own every table this file locks.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
        RAISE EXCEPTION 'workspace cutover: run as the table owner, not as a superuser or a role that bypasses row security.'
            USING ERRCODE = 'insufficient_privilege';
    END IF;
    SELECT string_agg(c.oid::regclass::text, ', ' ORDER BY c.oid::regclass::text) INTO ids
    FROM pg_catalog.pg_class c
    WHERE c.oid IN (SELECT l.relation FROM pg_catalog.pg_locks l
                    WHERE l.pid = pg_catalog.pg_backend_pid() AND l.locktype = 'relation' AND l.granted
                      AND l.mode IN ('ExclusiveLock', 'ShareRowExclusiveLock', 'AccessExclusiveLock'))
      AND c.relkind = 'r' AND c.relowner <> current_user::regrole;
    IF ids IS NOT NULL THEN
        RAISE EXCEPTION 'workspace cutover: the effective role must own every application table; not owned: %.', ids
            USING ERRCODE = 'insufficient_privilege';
    END IF;

    -- Preparation installs forced row security with versioned policies. Never run on a database without it.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = ANY (pg_temp.cutover_secured())
               AND NOT (c.relrowsecurity AND c.relforcerowsecurity))
       OR EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = ANY (pg_temp.cutover_secured())
                  AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_policy p WHERE p.polrelid = c.oid))
       OR (SELECT c.relrowsecurity FROM pg_catalog.pg_class c WHERE c.oid = 'auth."WorkspaceInstallation"'::regclass) THEN
        RAISE EXCEPTION 'workspace cutover: forced workspace row security is missing; run database preparation first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    security_before := pg_temp.cutover_row_security();
    PERFORM pg_temp.cutover_set_force(false);

    IF name_value <> '' AND (pg_catalog.char_length(name_value) > 128
        OR name_value ~ '^[\s\u00a0\u0085\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]'
        OR name_value ~ '[\s\u00a0\u0085\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]$'
        OR name_value ~ '[\u0001-\u001f\u007f-\u009f\u2028\u2029]') THEN
        RAISE EXCEPTION 'workspace cutover: workspace_name must be 1 to 128 characters without surrounding spaces or control characters.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF owner_text <> '' AND NOT pg_catalog.pg_input_is_valid(owner_text, 'uuid') THEN
        RAISE EXCEPTION 'workspace cutover: first_owner must be exactly one user ID.' USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF (incident <> '' AND incident !~ reference) OR (actor <> '' AND actor !~ reference) THEN
        RAISE EXCEPTION 'workspace cutover: incident and actor must be short references (letters, digits and . _ : # / -, at most 64).'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF given_inventory <> '' AND given_inventory !~ '^[0-9a-f]{64}$' THEN
        RAISE EXCEPTION 'workspace cutover: inventory must be the 64-character fingerprint the dry run printed.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    decided := name_value <> '' AND owner_text <> '' AND incident <> '' AND actor <> '' AND given_inventory <> '';
    IF apply_value = 'on' AND NOT decided THEN
        RAISE EXCEPTION 'workspace cutover: apply needs workspace_name, first_owner, incident, actor and the reviewed inventory.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    -- The source inventory, bound by the fingerprint. Stamps and counters are excluded: they change on every sign-in.
    SELECT pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(marker || E'\n' || array_to_string(allowlist, ',') || E'\n' ||
        coalesce(string_agg(x, E'\n' ORDER BY x), ''), 'UTF8')), 'hex')
    INTO fp FROM (
        SELECT pg_catalog.format('user %s confirmed=%s invited=%s password=%s external=%s lockout=%s lock=%s revocation=%s',
            u."Id", u."EmailConfirmed", u."InvitedAt" IS NOT NULL, NULLIF(u."PasswordHash", '') IS NOT NULL,
            EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id"),
            u."LockoutEnabled" AND u."LockoutEnd" > t,
            (SELECT a."LockId" FROM auth."AdministrativeLocks" a WHERE a."UserId" = u."Id"),
            (SELECT r."LockId" FROM auth."OwnershipRevocations" r WHERE r."UserId" = u."Id")) AS x
        FROM auth."Users" u
        UNION ALL
        SELECT pg_catalog.format('role %s name=%s scope=%s all=%s permissions=%s', r."Id", r."Name", r."Scope",
            r."GrantsAllPermissions", (SELECT coalesce(array_agg(DISTINCT c."ClaimValue" ORDER BY c."ClaimValue"), '{}')
                                      FROM auth."RoleClaims" c WHERE c."RoleId" = r."Id" AND c."ClaimType" = 'permission'))
        FROM auth."Roles" r
        UNION ALL
        SELECT pg_catalog.format('assignment %s %s', ur."UserId", ur."RoleId") FROM auth."UserRoles" ur) s;

    -- Existing directory state: only an exact earlier run of this file is accepted, and then nothing changes.
    SELECT * INTO installed FROM auth."WorkspaceInstallation";
    IF FOUND THEN
        IF installed."Multiple" THEN
            RAISE EXCEPTION 'workspace cutover: multiple workspaces are already enabled; this script applies only to a legacy installation.'
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
        IF EXISTS (
            SELECT 1 FROM audit."AuditEvents" e
            WHERE e."Action" = 'AdminCreateWorkspace' AND e."UserId" IS NULL
              AND e."Metadata" ->> 'source' = marker AND e."Metadata" ->> 'tenantId' = installed."DefaultWorkspaceId"::text) THEN
            INSERT INTO cutover_state (outcome, fingerprint, tenant_id, row_security)
            VALUES ('already_cut_over', fp, installed."DefaultWorkspaceId", security_before);
            RETURN;
        END IF;
        RAISE EXCEPTION 'workspace cutover: an installation record exists that this file did not write; restore the pre-cutover backup or investigate.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF EXISTS (SELECT 1 FROM auth."WorkspaceSupportGrants")
       OR EXISTS (SELECT 1 FROM auth."Workspaces") OR EXISTS (SELECT 1 FROM auth."WorkspaceMemberships")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceRoles") OR EXISTS (SELECT 1 FROM auth."WorkspaceRoleAssignments")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceRolePermissions") OR EXISTS (SELECT 1 FROM auth."WorkspaceOwnerOffers")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceInvitations") OR EXISTS (SELECT 1 FROM audit."WorkspaceAuditEvents") THEN
        RAISE EXCEPTION 'workspace cutover: workspace rows exist without an installation record; restore the pre-cutover backup or investigate.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- A permission that was unknown to v2.6.3 was inert. A matching string must never silently
    -- become a platform grant when this version starts, even on a currently unassigned role.
    SELECT string_agg(DISTINCT r."Id"::text, ', ' ORDER BY r."Id"::text) INTO ids
    FROM auth."Roles" r JOIN auth."RoleClaims" c ON c."RoleId" = r."Id"
    WHERE r."Scope" = 'Platform' AND NOT r."GrantsAllPermissions" AND c."ClaimType" = 'permission'
      AND c."ClaimValue" IN ('platform.users.view', 'platform.users.view_pii', 'platform.users.manage',
          'platform.users.assign_roles', 'platform.users.manage_2fa', 'platform.roles.view', 'platform.roles.manage',
          'workspaces.manage', 'platform_operators.recover');
    IF ids IS NOT NULL THEN
        RAISE EXCEPTION 'workspace cutover: newly recognized platform grants on role(s) %. Remove these claims and review grants after cutover.', ids
            USING ERRCODE = 'check_violation';
    END IF;

    -- Legacy lock reconciliation must be complete: every effective lockout is an administrative incident.
    SELECT string_agg(u."Id"::text, ', ' ORDER BY u."Id") INTO ids FROM auth."Users" u
    WHERE u."LockoutEnabled" AND u."LockoutEnd" > t
      AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" a WHERE a."UserId" = u."Id");
    IF ids IS NOT NULL THEN
        RAISE EXCEPTION 'workspace cutover: unreconciled lockouts for %; finish legacy lock reconciliation first.', ids
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- Queued work carries no workspace scope and must be drained, including delayed retries.
    IF pg_catalog.to_regclass('hangfire.job') IS NOT NULL THEN
        EXECUTE 'LOCK TABLE hangfire.job IN SHARE MODE NOWAIT';
        EXECUTE 'SELECT count(*) FROM hangfire.job WHERE statename IN (''Enqueued'', ''Processing'', ''Scheduled'', ''Awaiting'')'
            INTO hangfire_pending;
        IF hangfire_pending > 0 THEN
            RAISE EXCEPTION 'workspace cutover: % queued, running or delayed job(s); drain the job queue first.', hangfire_pending
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
    END IF;

    INSERT INTO cutover_accounts (user_id, treatment)
    SELECT u."Id", CASE
        WHEN EXISTS (SELECT 1 FROM auth."UserRoles" ur JOIN auth."Roles" r ON r."Id" = ur."RoleId"
                     WHERE ur."UserId" = u."Id" AND r."Scope" = 'Platform' AND r."GrantsAllPermissions") THEN 'operator'
        WHEN NOT u."EmailConfirmed" OR u."InvitedAt" IS NOT NULL THEN 'excluded_unverified'
        ELSE 'member' END
    FROM auth."Users" u;

    INSERT INTO cutover_roles (role_id, name, normalized, copied, dropped)
    SELECT r."Id", r."Name", '',
        coalesce(array_agg(DISTINCT c."ClaimValue" ORDER BY c."ClaimValue") FILTER (WHERE c."ClaimValue" = ANY (allowlist)), '{}'),
        coalesce(array_agg(DISTINCT c."ClaimValue" ORDER BY c."ClaimValue") FILTER (WHERE NOT c."ClaimValue" = ANY (allowlist)), '{}')
    FROM auth."Roles" r
    LEFT JOIN auth."RoleClaims" c ON c."RoleId" = r."Id" AND c."ClaimType" = 'permission' AND c."ClaimValue" IS NOT NULL
    WHERE r."Scope" = 'Tenant'
    GROUP BY r."Id", r."Name";

    -- Only names that WorkspaceRoleName accepts unchanged. Printable ASCII keeps NFKC and invariant upper-casing exact.
    SELECT string_agg(role_id::text, ', ' ORDER BY role_id) INTO ids FROM cutover_roles
    WHERE cardinality(copied) > 0 AND (name !~ '^[ -~]+$' OR pg_catalog.char_length(pg_catalog.btrim(name, ' ')) NOT BETWEEN 1 AND 64);
    IF ids IS NOT NULL THEN
        RAISE EXCEPTION 'workspace cutover: role(s) % need a printable ASCII name of at most 64 characters before they can be copied.', ids
            USING ERRCODE = 'check_violation';
    END IF;
    UPDATE cutover_roles SET name = pg_catalog.btrim(name, ' '), normalized = pg_catalog.upper(pg_catalog.btrim(name, ' ') COLLATE "C")
    WHERE cardinality(copied) > 0;
    IF EXISTS (SELECT normalized FROM cutover_roles WHERE cardinality(copied) > 0 GROUP BY normalized HAVING count(*) > 1) THEN
        RAISE EXCEPTION 'workspace cutover: two copied roles would share a workspace role name; rename one first.'
            USING ERRCODE = 'check_violation';
    END IF;

    IF given_inventory <> '' AND given_inventory <> fp THEN
        RAISE EXCEPTION 'workspace cutover: the inventory changed since review (now %); review the new dry run.', fp
            USING ERRCODE = 'serialization_failure';
    END IF;

    IF owner_text <> '' THEN
        nominee := owner_text::uuid;
        -- The same global eligibility as an operator nomination and its acceptance.
        SELECT u."EmailConfirmed", u."InvitedAt" IS NULL AS not_invited, a.treatment,
               NULLIF(u."PasswordHash", '') IS NOT NULL OR EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id") AS can_sign_in,
               EXISTS (SELECT 1 FROM auth."AdministrativeLocks" k WHERE k."UserId" = u."Id") AS locked
        INTO n FROM auth."Users" u JOIN cutover_accounts a ON a.user_id = u."Id" WHERE u."Id" = nominee;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'workspace cutover: no account %.', nominee USING ERRCODE = 'no_data_found';
        END IF;
        IF n.treatment = 'operator' THEN
            RAISE EXCEPTION 'workspace cutover: % is a platform operator and cannot be nominated.', nominee USING ERRCODE = 'check_violation';
        END IF;
        IF NOT n."EmailConfirmed" OR NOT n.not_invited OR n.locked OR NOT n.can_sign_in THEN
            RAISE EXCEPTION 'workspace cutover: % is not eligible: it needs a confirmed email, no pending invitation, no administrative lock and a way to sign in.',
                nominee USING ERRCODE = 'check_violation';
        END IF;
    END IF;

    -- An expired offer can only be reissued by an eligible operator, and a repeat run changes nothing.
    IF owner_text <> '' AND NOT EXISTS (
        SELECT 1 FROM auth."Users" u JOIN cutover_accounts a ON a.user_id = u."Id" AND a.treatment = 'operator'
        WHERE u."EmailConfirmed" AND u."InvitedAt" IS NULL AND NULLIF(u."PasswordHash", '') IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" k WHERE k."UserId" = u."Id")) THEN
        RAISE EXCEPTION 'workspace cutover: no confirmed platform operator with password sign-in and without a pending invitation or administrative lock; resolve operator recovery first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    INSERT INTO cutover_state (outcome, fingerprint, nominee, revocation, row_security)
    VALUES (CASE WHEN decided THEN 'cut_over' ELSE 'review' END, fp, nominee,
            (SELECT r."LockId" FROM auth."OwnershipRevocations" r WHERE r."UserId" = nominee), security_before);
END
$$;

-- Row security is forced again before anything is written.
DO $$ BEGIN PERFORM pg_temp.cutover_set_force(true); END $$;
SET LOCAL row_security = on;

-- Phase 2: writes, all through the workspace policies bound to the new workspace.
DO $$
DECLARE
    marker CONSTANT text := 'workspace-cutover v2';
    t CONSTANT timestamptz := pg_catalog.transaction_timestamp();
    s record;
    tenant uuid := pg_catalog.gen_random_uuid();
    offer uuid := pg_catalog.gen_random_uuid();
    name_value CONSTANT text := pg_catalog.current_setting('workspace_cutover.workspace_name');
    n_members int;
    n_unverified int;
    n_operators int;
    n_roles int;
    n_assignments int;
    n_tokens int;
    n_sessions int;
    n_challenges int;
    n_approvals int;
    n_stamps int;
    n_links int;
BEGIN
    SELECT * INTO s FROM cutover_state;
    IF s.outcome <> 'cut_over' THEN
        RETURN;
    END IF;
    IF pg_temp.cutover_row_security() IS DISTINCT FROM s.row_security THEN
        RAISE EXCEPTION 'workspace cutover: row security did not return to its starting state.' USING ERRCODE = 'internal_error';
    END IF;

    PERFORM pg_catalog.set_config('app.tenant_id', tenant::text, true);
    PERFORM pg_catalog.set_config('app.owner_offer', 'nominate', true);
    PERFORM pg_catalog.set_config('app.account_id', '', true);
    PERFORM pg_catalog.set_config('app.platform_directory', '', true);

    -- Every credential issued by the legacy build dies with the cutover.
    UPDATE auth."RefreshTokens" SET "Invalidated" = true WHERE NOT "Invalidated" AND "ExpiredAt" > t;
    GET DIAGNOSTICS n_tokens = ROW_COUNT;
    UPDATE auth."Sessions" SET "RevokedAt" = t WHERE "RevokedAt" IS NULL AND "ExpiresAt" > t;
    GET DIAGNOSTICS n_sessions = ROW_COUNT;
    UPDATE auth."TwoFactorChallenges" SET "Used" = true WHERE NOT "Used" AND "ExpiresAt" > t;
    GET DIAGNOSTICS n_challenges = ROW_COUNT;
    UPDATE public."AssistantActionApprovals" SET "ExpiresAt" = t WHERE "ExpiresAt" > t;
    GET DIAGNOSTICS n_approvals = ROW_COUNT;
    -- A new security stamp also voids the account's pending reset and verification links. An account without a password
    -- or external login holds no credential to void, so it keeps its stamp and its pending invitation link.
    SELECT count(*) INTO n_links FROM auth."EmailTokens" e JOIN auth."Users" u ON u."Id" = e."UserId"
    WHERE NOT e."Used" AND e."ExpiresAt" > t
      AND (NULLIF(u."PasswordHash", '') IS NOT NULL OR EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id"));
    UPDATE auth."Users" u SET "SecurityStamp" = pg_catalog.upper(pg_catalog.replace(pg_catalog.gen_random_uuid()::text, '-', '')),
        "ConcurrencyStamp" = pg_catalog.gen_random_uuid()::text
    WHERE NULLIF(u."PasswordHash", '') IS NOT NULL OR EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id");
    GET DIAGNOSTICS n_stamps = ROW_COUNT;

    INSERT INTO auth."Workspaces" ("Id", "Name", "Status") VALUES (tenant, name_value, 'Pending');
    INSERT INTO auth."WorkspaceInstallation" ("Singleton", "DefaultWorkspaceId", "Multiple") VALUES (true, tenant, false);

    UPDATE cutover_accounts SET membership_id = pg_catalog.gen_random_uuid() WHERE treatment = 'member';
    INSERT INTO auth."WorkspaceMemberships" ("TenantId", "Id", "UserId", "Owner", "OwnerApprovedAfterLockId", "Suspended")
    SELECT tenant, membership_id, user_id, false, NULL, false FROM cutover_accounts WHERE membership_id IS NOT NULL;

    UPDATE cutover_roles SET workspace_role_id = pg_catalog.gen_random_uuid() WHERE cardinality(copied) > 0;
    INSERT INTO auth."WorkspaceRoles" ("TenantId", "Id", "Name", "NormalizedName", "Rank")
    SELECT tenant, workspace_role_id, name, normalized, 0 FROM cutover_roles WHERE workspace_role_id IS NOT NULL;
    INSERT INTO auth."WorkspaceRolePermissions" ("TenantId", "RoleId", "Permission")
    SELECT tenant, r.workspace_role_id, p FROM cutover_roles r, unnest(r.copied) p WHERE r.workspace_role_id IS NOT NULL;
    INSERT INTO auth."WorkspaceRoleAssignments" ("TenantId", "MembershipId", "RoleId")
    SELECT tenant, a.membership_id, r.workspace_role_id
    FROM auth."UserRoles" ur
    JOIN cutover_accounts a ON a.user_id = ur."UserId" AND a.membership_id IS NOT NULL
    JOIN cutover_roles r ON r.role_id = ur."RoleId" AND r.workspace_role_id IS NOT NULL;
    GET DIAGNOSTICS n_assignments = ROW_COUNT;

    SELECT count(*) FILTER (WHERE treatment = 'member'), count(*) FILTER (WHERE treatment = 'excluded_unverified'),
           count(*) FILTER (WHERE treatment = 'operator')
    INTO n_members, n_unverified, n_operators FROM cutover_accounts;
    SELECT count(*) INTO n_roles FROM cutover_roles WHERE workspace_role_id IS NOT NULL;

    -- The platform receipt shares the offer's ID, as an operator nomination does. No application actor exists offline.
    INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
    VALUES (offer, NULL, 'AdminCreateWorkspace', 'User', s.nominee,
            pg_catalog.jsonb_build_object(
                'tenantId', tenant, 'source', marker,
                'incident', pg_catalog.current_setting('workspace_cutover.incident'),
                'actor', pg_catalog.current_setting('workspace_cutover.actor'),
                'databaseLogin', session_user::text, 'databaseRole', current_user::text,
                'inventory', s.fingerprint, 'members', n_members, 'excludedUnverified', n_unverified,
                'excludedOperators', n_operators, 'roles', n_roles, 'assignments', n_assignments,
                'revokedCredentials', n_tokens + n_sessions + n_challenges, 'expiredActionApprovals', n_approvals, 'voidedEmailLinks', n_links,
                'authorityScope', 'platform'),
            t);
    INSERT INTO auth."WorkspaceOwnerOffers" ("TenantId", "Id", "UserId", "ExpectedRevocationId", "WorkspaceName", "Kind", "ExpiresAt")
    VALUES (tenant, offer, s.nominee, s.revocation, name_value, 'FirstOwner', t + interval '72 hours');

    UPDATE cutover_state SET tenant_id = tenant, offer_id = offer, expires_at = t + interval '72 hours';
    INSERT INTO cutover_plan (kind, subject, detail) VALUES
        ('credentials', 'revoked', pg_catalog.format('refresh_tokens=%s sessions=%s two_factor_challenges=%s security_stamps=%s voided_email_links=%s expired_action_approvals=%s',
            n_tokens, n_sessions, n_challenges, n_stamps, n_links, n_approvals));
END
$$;

-- Phase 3: post-check under the forced policies, then the client check again just before COMMIT.
DO $$
DECLARE
    t CONSTANT timestamptz := pg_catalog.transaction_timestamp();
    s record;
    expected_members int;
    expected_assignments int;
BEGIN
    SELECT * INTO s FROM cutover_state;
    IF pg_temp.cutover_row_security() IS DISTINCT FROM s.row_security THEN
        RAISE EXCEPTION 'workspace cutover: row security differs from its starting state.' USING ERRCODE = 'internal_error';
    END IF;
    IF s.outcome = 'cut_over' THEN
        SELECT count(*) INTO expected_members FROM cutover_accounts WHERE membership_id IS NOT NULL;
        SELECT count(*) INTO expected_assignments FROM auth."UserRoles" ur
        JOIN cutover_accounts a ON a.user_id = ur."UserId" AND a.membership_id IS NOT NULL
        JOIN cutover_roles r ON r.role_id = ur."RoleId" AND r.workspace_role_id IS NOT NULL;
        IF (SELECT count(*) FROM auth."WorkspaceInstallation" i
            WHERE i."Singleton" AND i."DefaultWorkspaceId" = s.tenant_id AND NOT i."Multiple") <> 1
           OR (SELECT count(*) FROM auth."WorkspaceInstallation") <> 1
           OR NOT EXISTS (SELECT 1 FROM auth."Workspaces" w WHERE w."Id" = s.tenant_id AND w."Status" = 'Pending')
           OR (SELECT count(*) FROM auth."WorkspaceMemberships" m WHERE m."TenantId" = s.tenant_id) <> expected_members
           OR EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m WHERE m."TenantId" = s.tenant_id AND m."Owner")
           OR EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m JOIN cutover_accounts a ON a.user_id = m."UserId"
                      WHERE m."TenantId" = s.tenant_id AND (a.treatment <> 'member' OR m."Suspended"))
           OR NOT EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                          WHERE m."TenantId" = s.tenant_id AND m."UserId" = s.nominee AND NOT m."Suspended")
           OR (SELECT count(*) FROM auth."WorkspaceRoleAssignments" x WHERE x."TenantId" = s.tenant_id) <> expected_assignments
           OR EXISTS (SELECT 1 FROM auth."WorkspaceRolePermissions" p
                      WHERE p."TenantId" = s.tenant_id AND NOT p."Permission" = ANY (ARRAY['assistant.history', 'assistant.personal_keys', 'assistant.premium', 'assistant.restricted', 'assistant.use', 'roles.view']))
           OR (SELECT count(*) FROM auth."WorkspaceOwnerOffers" o
               WHERE o."TenantId" = s.tenant_id AND o."Id" = s.offer_id AND o."UserId" = s.nominee AND o."Kind" = 'FirstOwner'
                 AND o."ExpectedRevocationId" IS NOT DISTINCT FROM s.revocation AND o."ExpiresAt" = s.expires_at
                 AND o."PlatformAuditId" = s.offer_id) <> 1
           OR NOT EXISTS (SELECT 1 FROM audit."AuditEvents" e WHERE e."Id" = s.offer_id AND e."Action" = 'AdminCreateWorkspace'
                          AND e."TargetEntityId" = s.nominee AND e."Metadata" ->> 'tenantId' = s.tenant_id::text)
           OR EXISTS (SELECT 1 FROM public."AssistantActionApprovals" WHERE "ExpiresAt" > t)
           OR EXISTS (SELECT 1 FROM auth."Sessions" WHERE "RevokedAt" IS NULL AND "ExpiresAt" > t)
           OR EXISTS (SELECT 1 FROM auth."RefreshTokens" WHERE NOT "Invalidated" AND "ExpiredAt" > t)
           OR EXISTS (SELECT 1 FROM auth."TwoFactorChallenges" WHERE NOT "Used" AND "ExpiresAt" > t) THEN
            RAISE EXCEPTION 'workspace cutover: post-check failed.' USING ERRCODE = 'internal_error';
        END IF;
    END IF;
END
$$;

INSERT INTO cutover_plan (kind, subject, detail)
SELECT 'outcome', s.outcome, CASE s.outcome
    WHEN 'review' THEN 'inventory only; give workspace_name, first_owner, incident, actor and this inventory to plan the cutover'
    WHEN 'already_cut_over' THEN 'an earlier run of this file wrote the installation; nothing changes'
    ELSE pg_catalog.format('workspace=%s offer=%s first_owner=%s offer_expires=%s', s.tenant_id, s.offer_id, s.nominee, s.expires_at) END
FROM cutover_state s;
INSERT INTO cutover_plan (kind, subject, detail) SELECT 'inventory', fingerprint, 'source fingerprint' FROM cutover_state;
INSERT INTO cutover_plan (kind, subject, detail)
SELECT 'account', a.user_id::text, a.treatment || CASE WHEN a.user_id = s.nominee THEN ' first_owner_nominee' ELSE '' END
FROM cutover_accounts a, cutover_state s ORDER BY a.treatment, a.user_id;
INSERT INTO cutover_plan (kind, subject, detail)
SELECT 'role', r.role_id::text, CASE WHEN cardinality(r.copied) > 0
        THEN pg_catalog.format('copy name=%s rank=0 grants=%s dropped=%s', r.name, array_to_string(r.copied, ','), array_to_string(r.dropped, ','))
        ELSE pg_catalog.format('not copied (no workspace grant) dropped=%s', array_to_string(r.dropped, ',')) END
FROM cutover_roles r ORDER BY r.role_id;
INSERT INTO cutover_plan (kind, subject, detail)
SELECT 'role', r."Id"::text, 'not copied (platform scope)' FROM auth."Roles" r WHERE r."Scope" <> 'Tenant' ORDER BY r."Id";
INSERT INTO cutover_plan (kind, subject, detail)
SELECT 'global_grant_review', ur."UserId"::text, pg_catalog.format('role=%s permissions=%s', ur."RoleId", array_to_string(r.dropped, ','))
FROM auth."UserRoles" ur JOIN cutover_roles r ON r.role_id = ur."RoleId"
WHERE cardinality(r.dropped) > 0 ORDER BY ur."UserId", ur."RoleId";
INSERT INTO cutover_plan (kind, subject, detail)
SELECT 'retained', x.name, 'rows=' || x.n FROM (
    SELECT 'public.AssistantConversations' AS name, (SELECT count(*) FROM public."AssistantConversations") AS n
    UNION ALL SELECT 'public.AssistantPersonalKeys', (SELECT count(*) FROM public."AssistantPersonalKeys")
    UNION ALL SELECT 'audit.AuditEvents', (SELECT count(*) FROM audit."AuditEvents")) x;

SELECT kind, subject, detail FROM cutover_plan ORDER BY CASE kind WHEN 'outcome' THEN 0 WHEN 'inventory' THEN 1 ELSE 2 END, step;

\if :apply
DO $$ BEGIN PERFORM pg_temp.cutover_check_clients(); END $$;
COMMIT;
\echo workspace cutover: applied
\else
ROLLBACK;
\echo workspace cutover: dry run, rolled back
\endif
