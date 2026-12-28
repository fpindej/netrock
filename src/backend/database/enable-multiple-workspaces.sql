-- Enable multiple workspaces, version 1. Stop all replicas and verify a restorable backup before applying.
--
-- Moves a cut-over installation from one workspace (WorkspaceInstallation.Multiple = false) to explicit workspace
-- selection (Multiple = true). One way: no build or file turns it back. It changes only the installation mode. It
-- creates no workspace, membership, role, offer or invitation, and changes none. Run it once, offline, as the owner of
-- the application tables, connected directly (no pooler). Dry run by default; apply=on commits:
--
--     psql -X -q -v ON_ERROR_STOP=1 -f enable-multiple-workspaces.sql                          (inventory only)
--     psql -X -q -v ON_ERROR_STOP=1 -v default_workspace=<workspace id> -v incident=<ticket> \
--         -v actor=<handle> -v inventory=<fingerprint> -f enable-multiple-workspaces.sql          (dry run)
--     ... -v apply=on -f enable-multiple-workspaces.sql                                           (apply)
--
-- default_workspace confirms the workspace the operator believes is the current default. It must equal the stored
-- DefaultWorkspaceId, and that workspace must be Active. The inventory fingerprint is a SHA-256 over the installation,
-- every workspace, membership, offer, invitation and support grant, and every account's sign-in, lock, revocation and
-- operator state, read after the locks. Apply needs the exact value a dry run printed. incident and actor are short
-- references for the receipt (letters, digits and . _ : # / -, at most 64 characters); never an email, name or secret.
--
-- Refuses unless: maintenance (no other client of this database, before the changes and again just before COMMIT,
-- every lock taken with NOWAIT, no queued, running or delayed job); the session is the table owner, not a superuser
-- or a role that bypasses row security; forced workspace row security is installed; exactly one installation record
-- with Multiple = false; directory rows exist only for the default workspace; that workspace is Active with at least
-- one recoverable owner who can sign in; at least one eligible platform operator remains; and no unexpired support
-- grant is open. Support grants already past their deadline but not yet closed are closed as Expired, with the same
-- ExpireWorkspaceSupport receipt the application writes.
--
-- Effects: Multiple = true; every live refresh token, session and two-factor challenge is revoked and every pending
-- assistant action approval expires, so every client signs in again and selects a workspace explicitly. Security
-- stamps are not rotated, so pending password reset and email verification links stay valid. One platform receipt,
-- AdminEnableMultipleWorkspaces, records the decision. Everything else is retained unchanged.
--
-- Everything runs in one serializable transaction that rolls back unless every check passes and apply is on. Like the
-- cutover, the read-only checks lift FORCE only while this transaction holds ACCESS EXCLUSIVE locks on those tables,
-- restore it before writing, write under the production policies and compare the row security state with the starting
-- state before COMMIT. It never creates database roles or grants privileges. Running it again after a successful
-- apply reports already_enabled and changes nothing. Rollback is a restore of the backup taken just before apply.

\set ON_ERROR_STOP on
\if :{?apply}
\else
\set apply off
\endif
\if :{?default_workspace}
\else
\set default_workspace ''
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
SET LOCAL enable_multiple.apply = :'apply';
SET LOCAL enable_multiple.default_workspace = :'default_workspace';
SET LOCAL enable_multiple.inventory = :'inventory';
SET LOCAL enable_multiple.incident = :'incident';
SET LOCAL enable_multiple.actor = :'actor';
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';
SET LOCAL TimeZone = 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
-- Fail instead of silently reading filtered rows. Lifted per phase below.
SET LOCAL row_security = off;

-- The operator gate first, as every operator change takes it, then everything read or written. An offline run never
-- queues behind a writer: a held lock means a client is still there.
LOCK TABLE auth."AdministrativeLocks" IN EXCLUSIVE MODE NOWAIT;
LOCK TABLE auth."OwnershipRevocations", auth."Users", auth."Roles", auth."UserRoles", auth."UserLogins",
    auth."RefreshTokens", auth."Sessions", auth."TwoFactorChallenges", public."AssistantActionApprovals",
    public."AssistantConversations", audit."AuditEvents"
    IN SHARE ROW EXCLUSIVE MODE NOWAIT;
LOCK TABLE auth."WorkspaceSupportGrants", auth."WorkspaceInstallation", auth."Workspaces", auth."WorkspaceMemberships", auth."WorkspaceRoles",
    auth."WorkspaceRoleAssignments", auth."WorkspaceRolePermissions", auth."WorkspaceOwnerOffers",
    auth."WorkspaceInvitations", auth."AssistantWorkspaceUsage", auth."AssistantWorkspacePolicies", auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage",
    auth."WorkspaceConversations", auth."WorkspaceExchanges", audit."WorkspaceAuditEvents" IN ACCESS EXCLUSIVE MODE NOWAIT;

CREATE TEMP TABLE enable_state (outcome text NOT NULL, fingerprint text NOT NULL, tenant_id uuid, receipt uuid,
    row_security text NOT NULL) ON COMMIT DROP;
CREATE TEMP TABLE enable_grants (grant_id uuid PRIMARY KEY, operator_id uuid NOT NULL, tenant_id uuid NOT NULL,
    receipt uuid NOT NULL) ON COMMIT DROP;
CREATE TEMP TABLE enable_plan (step int GENERATED ALWAYS AS IDENTITY, kind text NOT NULL, subject text NOT NULL,
    detail text NOT NULL) ON COMMIT DROP;

-- Other clients of this database. The statistics snapshot is cleared first, or a second call in the same
-- transaction would return the first answer. Unidentified sessions fail closed.
CREATE FUNCTION pg_temp.enable_check_clients() RETURNS void LANGUAGE plpgsql AS $$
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
        RAISE EXCEPTION 'enable multiple workspaces: % other client connection(s) to this database; stop every application instance, worker and tool first.',
            others USING ERRCODE = 'object_in_use';
    END IF;
    IF hidden > 0 THEN
        RAISE EXCEPTION 'enable multiple workspaces: % unidentified connection(s); check for clients or background workers, then retry.',
            hidden USING ERRCODE = 'object_in_use';
    END IF;
END
$$;

-- The workspace tables under forced row security.
CREATE FUNCTION pg_temp.enable_secured() RETURNS regclass[] LANGUAGE sql STABLE AS $$
    SELECT ARRAY['auth."WorkspaceSupportGrants"'::regclass, 'auth."Workspaces"'::regclass, 'auth."WorkspaceMemberships"'::regclass,
        'auth."WorkspaceRoles"'::regclass, 'auth."WorkspaceRoleAssignments"'::regclass,
        'auth."WorkspaceRolePermissions"'::regclass, 'auth."WorkspaceOwnerOffers"'::regclass,
        'auth."WorkspaceInvitations"'::regclass, 'auth."AssistantWorkspaceUsage"'::regclass,
        'auth."AssistantWorkspacePolicies"'::regclass,
        'auth."AssistantWorkspaceKeys"'::regclass, 'auth."AssistantFundingUsage"'::regclass,
        'auth."WorkspaceConversations"'::regclass, 'auth."WorkspaceExchanges"'::regclass, 'audit."WorkspaceAuditEvents"'::regclass]
$$;

-- Row security of the workspace tables: flags, and every policy with its definition and version marker.
CREATE FUNCTION pg_temp.enable_row_security() RETURNS text LANGUAGE sql AS $$
    SELECT string_agg(x, E'\n' ORDER BY x) FROM (
        SELECT pg_catalog.format('table %s rls=%s force=%s', c.oid::regclass, c.relrowsecurity, c.relforcerowsecurity) AS x
        FROM pg_catalog.pg_class c WHERE c.oid = ANY (pg_temp.enable_secured())
        UNION ALL
        SELECT pg_catalog.format('policy %s %s cmd=%s permissive=%s roles=%s using=%s check=%s marker=%s',
            p.polrelid::regclass, p.polname, p.polcmd, p.polpermissive, p.polroles::text,
            pg_catalog.pg_get_expr(p.polqual, p.polrelid), pg_catalog.pg_get_expr(p.polwithcheck, p.polrelid),
            pg_catalog.obj_description(p.oid, 'pg_policy'))
        FROM pg_catalog.pg_policy p WHERE p.polrelid = ANY (pg_temp.enable_secured())) s
$$;

CREATE FUNCTION pg_temp.enable_set_force(forced boolean) RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    t regclass;
BEGIN
    FOREACH t IN ARRAY pg_temp.enable_secured() LOOP
        -- As in the cutover: these assistant tables keep FORCE throughout and are never read here.
        CONTINUE WHEN t IN ('auth."AssistantWorkspaceUsage"'::regclass, 'auth."AssistantWorkspacePolicies"'::regclass,
            'auth."AssistantWorkspaceKeys"'::regclass, 'auth."AssistantFundingUsage"'::regclass,
            'auth."WorkspaceConversations"'::regclass, 'auth."WorkspaceExchanges"'::regclass);
        EXECUTE pg_catalog.format('ALTER TABLE %s %s ROW LEVEL SECURITY', t, CASE WHEN forced THEN 'FORCE' ELSE 'NO FORCE' END);
    END LOOP;
END
$$;

-- Every directory row of every workspace, identifiers and states only. Read only while FORCE is lifted. PL/pgSQL, so
-- creating it plans nothing under the forced policies.
CREATE FUNCTION pg_temp.enable_directory() RETURNS text LANGUAGE plpgsql AS $$
BEGIN
    RETURN (SELECT coalesce(string_agg(x, E'\n' ORDER BY x), '') FROM (
        SELECT pg_catalog.format('workspace %s status=%s', w."Id", w."Status") AS x FROM auth."Workspaces" w
        UNION ALL
        SELECT pg_catalog.format('membership %s %s user=%s owner=%s approval=%s suspended=%s', m."TenantId", m."Id",
            m."UserId", m."Owner", m."OwnerApprovedAfterLockId", m."Suspended") FROM auth."WorkspaceMemberships" m
        UNION ALL
        SELECT pg_catalog.format('role %s %s rank=%s', r."TenantId", r."Id", r."Rank") FROM auth."WorkspaceRoles" r
        UNION ALL
        SELECT pg_catalog.format('assignment %s %s %s', a."TenantId", a."MembershipId", a."RoleId") FROM auth."WorkspaceRoleAssignments" a
        UNION ALL
        SELECT pg_catalog.format('permission %s %s %s', p."TenantId", p."RoleId", p."Permission") FROM auth."WorkspaceRolePermissions" p
        UNION ALL
        SELECT pg_catalog.format('offer %s %s kind=%s user=%s expires=%s', o."TenantId", o."Id", o."Kind", o."UserId", o."ExpiresAt")
        FROM auth."WorkspaceOwnerOffers" o
        UNION ALL
        SELECT pg_catalog.format('invitation %s %s', i."TenantId", i."Id") FROM auth."WorkspaceInvitations" i) s);
END
$$;

-- Phase 1: checks and inventory. FORCE is lifted only inside this locked transaction so the owner can see every row.
DO $$
DECLARE
    marker CONSTANT text := 'enable-multiple-workspaces v1';
    reference CONSTANT text := '^[A-Za-z0-9][A-Za-z0-9._:#/-]{0,63}$';
    t CONSTANT timestamptz := pg_catalog.transaction_timestamp();
    apply_value CONSTANT text := pg_catalog.current_setting('enable_multiple.apply');
    workspace_text CONSTANT text := pg_catalog.current_setting('enable_multiple.default_workspace');
    given_inventory CONSTANT text := pg_catalog.current_setting('enable_multiple.inventory');
    incident CONSTANT text := pg_catalog.current_setting('enable_multiple.incident');
    actor CONSTANT text := pg_catalog.current_setting('enable_multiple.actor');
    decided boolean;
    security_before text;
    directory text;
    fp text;
    installed record;
    n_installations bigint;
    status text;
    ids text;
    hangfire_pending bigint := 0;
BEGIN
    IF apply_value NOT IN ('on', 'off') THEN
        RAISE EXCEPTION 'enable multiple workspaces: apply must be on or off.' USING ERRCODE = 'invalid_parameter_value';
    END IF;
    PERFORM pg_temp.enable_check_clients();

    -- The policies must bind this session, so neither a superuser nor a bypassing role may run it. After an authorized
    -- SET ROLE the effective role must own every table this file locks.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_roles WHERE rolname = current_user AND (rolsuper OR rolbypassrls)) THEN
        RAISE EXCEPTION 'enable multiple workspaces: run as the table owner, not as a superuser or a role that bypasses row security.'
            USING ERRCODE = 'insufficient_privilege';
    END IF;
    SELECT string_agg(c.oid::regclass::text, ', ' ORDER BY c.oid::regclass::text) INTO ids
    FROM pg_catalog.pg_class c
    WHERE c.oid IN (SELECT l.relation FROM pg_catalog.pg_locks l
                    WHERE l.pid = pg_catalog.pg_backend_pid() AND l.locktype = 'relation' AND l.granted
                      AND l.mode IN ('ExclusiveLock', 'ShareRowExclusiveLock', 'AccessExclusiveLock'))
      AND c.relkind = 'r' AND c.relowner <> current_user::regrole;
    IF ids IS NOT NULL THEN
        RAISE EXCEPTION 'enable multiple workspaces: the effective role must own every application table; not owned: %.', ids
            USING ERRCODE = 'insufficient_privilege';
    END IF;

    -- Preparation installs forced row security with versioned policies. Never run on a database without it.
    IF EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = ANY (pg_temp.enable_secured())
               AND NOT (c.relrowsecurity AND c.relforcerowsecurity))
       OR EXISTS (SELECT 1 FROM pg_catalog.pg_class c WHERE c.oid = ANY (pg_temp.enable_secured())
                  AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_policy p WHERE p.polrelid = c.oid))
       OR (SELECT c.relrowsecurity FROM pg_catalog.pg_class c WHERE c.oid = 'auth."WorkspaceInstallation"'::regclass) THEN
        RAISE EXCEPTION 'enable multiple workspaces: forced workspace row security is missing; run database preparation first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    security_before := pg_temp.enable_row_security();
    PERFORM pg_temp.enable_set_force(false);

    IF workspace_text <> '' AND NOT pg_catalog.pg_input_is_valid(workspace_text, 'uuid') THEN
        RAISE EXCEPTION 'enable multiple workspaces: default_workspace must be exactly one workspace ID.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF (incident <> '' AND incident !~ reference) OR (actor <> '' AND actor !~ reference) THEN
        RAISE EXCEPTION 'enable multiple workspaces: incident and actor must be short references (letters, digits and . _ : # / -, at most 64).'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF given_inventory <> '' AND given_inventory !~ '^[0-9a-f]{64}$' THEN
        RAISE EXCEPTION 'enable multiple workspaces: inventory must be the 64-character fingerprint the dry run printed.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    decided := workspace_text <> '' AND incident <> '' AND actor <> '' AND given_inventory <> '';
    IF apply_value = 'on' AND NOT decided THEN
        RAISE EXCEPTION 'enable multiple workspaces: apply needs default_workspace, incident, actor and the reviewed inventory.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    SELECT count(*) INTO n_installations FROM auth."WorkspaceInstallation";
    SELECT * INTO installed FROM auth."WorkspaceInstallation";
    IF n_installations <> 1 THEN
        RAISE EXCEPTION 'enable multiple workspaces: no installation record; run the workspace cutover first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF workspace_text <> '' AND workspace_text::uuid <> installed."DefaultWorkspaceId" THEN
        RAISE EXCEPTION 'enable multiple workspaces: % is not the current default workspace; check the installation and confirm again.',
            workspace_text USING ERRCODE = 'check_violation';
    END IF;

    directory := pg_temp.enable_directory();

    -- The source inventory, bound by the fingerprint. Stamps and counters are excluded: they change on every sign-in.
    SELECT pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(marker || E'\n' ||
        pg_catalog.format('installation default=%s multiple=%s', installed."DefaultWorkspaceId", installed."Multiple") || E'\n' ||
        directory || E'\n' || coalesce(string_agg(x, E'\n' ORDER BY x), ''), 'UTF8')), 'hex')
    INTO fp FROM (
        SELECT pg_catalog.format('user %s confirmed=%s invited=%s password=%s external=%s lock=%s revocation=%s',
            u."Id", u."EmailConfirmed", u."InvitedAt" IS NOT NULL, NULLIF(u."PasswordHash", '') IS NOT NULL,
            EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id"),
            (SELECT a."LockId" FROM auth."AdministrativeLocks" a WHERE a."UserId" = u."Id"),
            (SELECT r."LockId" FROM auth."OwnershipRevocations" r WHERE r."UserId" = u."Id")) AS x
        FROM auth."Users" u
        UNION ALL
        SELECT pg_catalog.format('role %s scope=%s all=%s', r."Id", r."Scope", r."GrantsAllPermissions") FROM auth."Roles" r
        UNION ALL
        SELECT pg_catalog.format('assignment %s %s', ur."UserId", ur."RoleId") FROM auth."UserRoles" ur
        UNION ALL
        SELECT pg_catalog.format('support %s operator=%s tenant=%s ended=%s', g."Id", g."OperatorUserId", g."TenantId", g."EndReason")
        FROM auth."WorkspaceSupportGrants" g) s;

    -- Only the offline transition and an explicit fresh initialization can select this mode.
    IF installed."Multiple" THEN
        IF EXISTS (
            SELECT 1 FROM audit."AuditEvents" e
            WHERE e."Action" = 'AdminEnableMultipleWorkspaces' AND e."UserId" IS NULL
              AND e."Metadata" ->> 'source' IN (marker, 'database-preparation v1')
              AND e."Metadata" ->> 'tenantId' = installed."DefaultWorkspaceId"::text) THEN
            INSERT INTO enable_state (outcome, fingerprint, tenant_id, row_security)
            VALUES ('already_enabled', fp, installed."DefaultWorkspaceId", security_before);
            RETURN;
        END IF;
        RAISE EXCEPTION 'enable multiple workspaces: multiple workspaces are enabled without a matching preparation or transition receipt; investigate.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- One-workspace mode hides other workspaces. Enabling would expose them, so none may exist.
    IF EXISTS (SELECT 1 FROM auth."Workspaces" WHERE "Id" <> installed."DefaultWorkspaceId")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" <> installed."DefaultWorkspaceId")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceRoles" WHERE "TenantId" <> installed."DefaultWorkspaceId")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" <> installed."DefaultWorkspaceId")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceInvitations" WHERE "TenantId" <> installed."DefaultWorkspaceId")
       OR EXISTS (SELECT 1 FROM auth."WorkspaceSupportGrants" WHERE "TenantId" <> installed."DefaultWorkspaceId")
       OR EXISTS (SELECT 1 FROM audit."WorkspaceAuditEvents" WHERE "TenantId" <> installed."DefaultWorkspaceId") THEN
        RAISE EXCEPTION 'enable multiple workspaces: rows exist for a workspace other than the default; investigate before enabling.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    SELECT w."Status" INTO status FROM auth."Workspaces" w WHERE w."Id" = installed."DefaultWorkspaceId";
    IF status IS DISTINCT FROM 'Active' THEN
        RAISE EXCEPTION 'enable multiple workspaces: the default workspace is %, not Active; the first owner must accept, or an operator must resume it, first.',
            coalesce(status, 'missing') USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- WorkspaceAuthorityReader.RecoverableOwners, plus a way to sign in.
    IF NOT EXISTS (
        SELECT 1 FROM auth."WorkspaceMemberships" m JOIN auth."Users" u ON u."Id" = m."UserId"
        WHERE m."TenantId" = installed."DefaultWorkspaceId" AND m."Owner" AND NOT m."Suspended"
          AND u."EmailConfirmed" AND u."InvitedAt" IS NULL
          AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" k WHERE k."UserId" = u."Id")
          AND m."OwnerApprovedAfterLockId" IS NOT DISTINCT FROM (SELECT r."LockId" FROM auth."OwnershipRevocations" r WHERE r."UserId" = u."Id")
          AND (NULLIF(u."PasswordHash", '') IS NOT NULL OR EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id"))) THEN
        RAISE EXCEPTION 'enable multiple workspaces: the default workspace has no recoverable owner who can sign in; resolve ownership first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- Only an operator can provision further workspaces or reissue offers.
    IF NOT EXISTS (
        SELECT 1 FROM auth."Users" u
        WHERE EXISTS (SELECT 1 FROM auth."UserRoles" ur JOIN auth."Roles" r ON r."Id" = ur."RoleId"
                      WHERE ur."UserId" = u."Id" AND r."Scope" = 'Platform' AND r."GrantsAllPermissions")
          AND u."EmailConfirmed" AND u."InvitedAt" IS NULL AND NULLIF(u."PasswordHash", '') IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" k WHERE k."UserId" = u."Id")) THEN
        RAISE EXCEPTION 'enable multiple workspaces: no confirmed platform operator with password sign-in and without a pending invitation or administrative lock; resolve operator recovery first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- An unexpired grant has a holder and no offline actor can end it. It lasts at most 15 minutes: wait.
    SELECT string_agg(g."Id"::text, ', ' ORDER BY g."Id") INTO ids FROM auth."WorkspaceSupportGrants" g
    WHERE g."EndedAt" IS NULL AND g."ExpiresAt" > t;
    IF ids IS NOT NULL THEN
        RAISE EXCEPTION 'enable multiple workspaces: open support grant(s) %; wait until they expire, then retry.', ids
            USING ERRCODE = 'object_in_use';
    END IF;

    -- Queued work may carry the one-workspace context and must be drained, including delayed retries.
    IF pg_catalog.to_regclass('hangfire.job') IS NOT NULL THEN
        EXECUTE 'LOCK TABLE hangfire.job IN SHARE MODE NOWAIT';
        EXECUTE 'SELECT count(*) FROM hangfire.job WHERE statename IN (''Enqueued'', ''Processing'', ''Scheduled'', ''Awaiting'')'
            INTO hangfire_pending;
        IF hangfire_pending > 0 THEN
            RAISE EXCEPTION 'enable multiple workspaces: % queued, running or delayed job(s); drain the job queue first.', hangfire_pending
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
    END IF;

    IF given_inventory <> '' AND given_inventory <> fp THEN
        RAISE EXCEPTION 'enable multiple workspaces: the inventory changed since review (now %); review the new dry run.', fp
            USING ERRCODE = 'serialization_failure';
    END IF;

    INSERT INTO enable_grants (grant_id, operator_id, tenant_id, receipt)
    SELECT g."Id", g."OperatorUserId", g."TenantId", pg_catalog.gen_random_uuid()
    FROM auth."WorkspaceSupportGrants" g WHERE g."EndedAt" IS NULL AND g."ExpiresAt" <= t;

    INSERT INTO enable_state (outcome, fingerprint, tenant_id, row_security)
    VALUES (CASE WHEN decided THEN 'enable' ELSE 'review' END, fp, installed."DefaultWorkspaceId", security_before);

    INSERT INTO enable_plan (kind, subject, detail)
    SELECT 'owner', m."UserId"::text, 'recoverable owner of the default workspace'
    FROM auth."WorkspaceMemberships" m JOIN auth."Users" u ON u."Id" = m."UserId"
    WHERE m."TenantId" = installed."DefaultWorkspaceId" AND m."Owner" AND NOT m."Suspended"
      AND u."EmailConfirmed" AND u."InvitedAt" IS NULL
      AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" k WHERE k."UserId" = u."Id")
      AND m."OwnerApprovedAfterLockId" IS NOT DISTINCT FROM (SELECT r."LockId" FROM auth."OwnershipRevocations" r WHERE r."UserId" = u."Id")
      AND (NULLIF(u."PasswordHash", '') IS NOT NULL OR EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = u."Id"))
    ORDER BY m."UserId";
    INSERT INTO enable_plan (kind, subject, detail)
    SELECT 'operator', u."Id"::text, 'eligible platform operator'
    FROM auth."Users" u
    WHERE EXISTS (SELECT 1 FROM auth."UserRoles" ur JOIN auth."Roles" r ON r."Id" = ur."RoleId"
                  WHERE ur."UserId" = u."Id" AND r."Scope" = 'Platform' AND r."GrantsAllPermissions")
      AND u."EmailConfirmed" AND u."InvitedAt" IS NULL AND NULLIF(u."PasswordHash", '') IS NOT NULL
      AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" k WHERE k."UserId" = u."Id")
    ORDER BY u."Id";
    INSERT INTO enable_plan (kind, subject, detail)
    SELECT 'retained', x.name, 'rows=' || x.n FROM (
        SELECT 'auth.WorkspaceMemberships' AS name, (SELECT count(*) FROM auth."WorkspaceMemberships") AS n
        UNION ALL SELECT 'auth.WorkspaceMemberships suspended', (SELECT count(*) FROM auth."WorkspaceMemberships" WHERE "Suspended")
        UNION ALL SELECT 'auth.WorkspaceRoles', (SELECT count(*) FROM auth."WorkspaceRoles")
        UNION ALL SELECT 'auth.WorkspaceOwnerOffers', (SELECT count(*) FROM auth."WorkspaceOwnerOffers")
        UNION ALL SELECT 'auth.WorkspaceInvitations', (SELECT count(*) FROM auth."WorkspaceInvitations")
        -- LegacyAssistantHistoryConversion runs only before the first owner accepts: these rows no longer move.
        UNION ALL SELECT 'public.AssistantConversations (legacy, not converted)', (SELECT count(*) FROM public."AssistantConversations")) x;
END
$$;

-- Row security is forced again before anything is written.
DO $$ BEGIN PERFORM pg_temp.enable_set_force(true); END $$;
SET LOCAL row_security = on;

-- Phase 2: writes. The support grants are written under their production close policy.
DO $$
DECLARE
    marker CONSTANT text := 'enable-multiple-workspaces v1';
    t CONSTANT timestamptz := pg_catalog.transaction_timestamp();
    s record;
    receipt_id uuid := pg_catalog.gen_random_uuid();
    n_tokens int;
    n_sessions int;
    n_challenges int;
    n_approvals int;
    n_grants int;
    n_installation int;
BEGIN
    SELECT * INTO s FROM enable_state;
    IF s.outcome <> 'enable' THEN
        RETURN;
    END IF;
    IF pg_temp.enable_row_security() IS DISTINCT FROM s.row_security THEN
        RAISE EXCEPTION 'enable multiple workspaces: row security did not return to its starting state.' USING ERRCODE = 'internal_error';
    END IF;

    -- Overdue grants close exactly as the application closes them: Expired, no actor, one receipt each.
    UPDATE auth."WorkspaceSupportGrants" g SET "EndedAt" = t, "EndReason" = 'Expired', "EndedByUserId" = NULL
    FROM enable_grants e WHERE g."Id" = e.grant_id AND g."EndedAt" IS NULL;
    GET DIAGNOSTICS n_grants = ROW_COUNT;
    IF n_grants <> (SELECT count(*) FROM enable_grants) THEN
        RAISE EXCEPTION 'enable multiple workspaces: support grants changed during the run.' USING ERRCODE = 'internal_error';
    END IF;
    INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
    SELECT e.receipt, NULL, 'ExpireWorkspaceSupport', 'User', e.operator_id,
           pg_catalog.jsonb_build_object('tenantId', e.tenant_id, 'grantId', e.grant_id, 'authorityScope', 'platform'), t
    FROM enable_grants e;

    -- Every client re-establishes its context: sign in again, then select a workspace explicitly.
    UPDATE auth."RefreshTokens" SET "Invalidated" = true WHERE NOT "Invalidated" AND "ExpiredAt" > t;
    GET DIAGNOSTICS n_tokens = ROW_COUNT;
    UPDATE auth."Sessions" SET "RevokedAt" = t WHERE "RevokedAt" IS NULL AND "ExpiresAt" > t;
    GET DIAGNOSTICS n_sessions = ROW_COUNT;
    UPDATE auth."TwoFactorChallenges" SET "Used" = true WHERE NOT "Used" AND "ExpiresAt" > t;
    GET DIAGNOSTICS n_challenges = ROW_COUNT;
    UPDATE public."AssistantActionApprovals" SET "ExpiresAt" = t WHERE "ExpiresAt" > t;
    GET DIAGNOSTICS n_approvals = ROW_COUNT;

    UPDATE auth."WorkspaceInstallation" SET "Multiple" = true
    WHERE "Singleton" AND "DefaultWorkspaceId" = s.tenant_id AND NOT "Multiple";
    GET DIAGNOSTICS n_installation = ROW_COUNT;
    IF n_installation <> 1 THEN
        RAISE EXCEPTION 'enable multiple workspaces: the installation changed during the run.' USING ERRCODE = 'internal_error';
    END IF;

    -- No application actor exists offline. The receipt targets the default workspace's installation decision.
    INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
    VALUES (receipt_id, NULL, 'AdminEnableMultipleWorkspaces', NULL, NULL,
            pg_catalog.jsonb_build_object(
                'tenantId', s.tenant_id, 'source', marker,
                'incident', pg_catalog.current_setting('enable_multiple.incident'),
                'actor', pg_catalog.current_setting('enable_multiple.actor'),
                'databaseLogin', session_user::text, 'databaseRole', current_user::text,
                'inventory', s.fingerprint, 'closedSupportGrants', n_grants,
                'revokedCredentials', n_tokens + n_sessions + n_challenges, 'expiredActionApprovals', n_approvals,
                'authorityScope', 'platform'),
            t);

    UPDATE enable_state SET receipt = receipt_id;
    INSERT INTO enable_plan (kind, subject, detail) VALUES
        ('credentials', 'revoked', pg_catalog.format('refresh_tokens=%s sessions=%s two_factor_challenges=%s expired_action_approvals=%s',
            n_tokens, n_sessions, n_challenges, n_approvals)),
        ('support_grants', 'closed', pg_catalog.format('expired=%s', n_grants));
END
$$;

-- Phase 3: post-check under the forced policies, then the client check again just before COMMIT. No workspace
-- directory table is written, so none needs an unfiltered read here.
DO $$
DECLARE
    t CONSTANT timestamptz := pg_catalog.transaction_timestamp();
    s record;
BEGIN
    SELECT * INTO s FROM enable_state;
    IF pg_temp.enable_row_security() IS DISTINCT FROM s.row_security THEN
        RAISE EXCEPTION 'enable multiple workspaces: row security differs from its starting state.' USING ERRCODE = 'internal_error';
    END IF;
    IF s.outcome = 'enable' THEN
        IF (SELECT count(*) FROM auth."WorkspaceInstallation" i
            WHERE i."Singleton" AND i."DefaultWorkspaceId" = s.tenant_id AND i."Multiple") <> 1
           OR (SELECT count(*) FROM auth."WorkspaceInstallation") <> 1
           OR (SELECT count(*) FROM audit."AuditEvents" e WHERE e."Id" = s.receipt AND e."Action" = 'AdminEnableMultipleWorkspaces'
               AND e."Metadata" ->> 'tenantId' = s.tenant_id::text) <> 1
           OR EXISTS (SELECT 1 FROM auth."WorkspaceSupportGrants" WHERE "EndedAt" IS NULL)
           OR EXISTS (SELECT 1 FROM enable_grants e WHERE NOT EXISTS (
                SELECT 1 FROM audit."AuditEvents" a WHERE a."Id" = e.receipt AND a."Action" = 'ExpireWorkspaceSupport'))
           OR EXISTS (SELECT 1 FROM public."AssistantActionApprovals" WHERE "ExpiresAt" > t)
           OR EXISTS (SELECT 1 FROM auth."Sessions" WHERE "RevokedAt" IS NULL AND "ExpiresAt" > t)
           OR EXISTS (SELECT 1 FROM auth."RefreshTokens" WHERE NOT "Invalidated" AND "ExpiredAt" > t)
           OR EXISTS (SELECT 1 FROM auth."TwoFactorChallenges" WHERE NOT "Used" AND "ExpiresAt" > t) THEN
            RAISE EXCEPTION 'enable multiple workspaces: post-check failed.' USING ERRCODE = 'internal_error';
        END IF;
    END IF;
END
$$;

INSERT INTO enable_plan (kind, subject, detail)
SELECT 'outcome', s.outcome, CASE s.outcome
    WHEN 'review' THEN 'inventory only; give default_workspace, incident, actor and this inventory to plan the transition'
    WHEN 'already_enabled' THEN 'multiple workspaces are already enabled; nothing changes'
    ELSE pg_catalog.format('default_workspace=%s multiple=true receipt=%s', s.tenant_id, s.receipt) END
FROM enable_state s;
INSERT INTO enable_plan (kind, subject, detail) SELECT 'inventory', fingerprint, 'source fingerprint' FROM enable_state;
INSERT INTO enable_plan (kind, subject, detail)
SELECT 'default_workspace', tenant_id::text, 'stored default; confirm it with default_workspace' FROM enable_state;

SELECT kind, subject, detail FROM enable_plan
ORDER BY CASE kind WHEN 'outcome' THEN 0 WHEN 'inventory' THEN 1 WHEN 'default_workspace' THEN 2 ELSE 3 END, step;

\if :apply
DO $$ BEGIN PERFORM pg_temp.enable_check_clients(); END $$;
COMMIT;
\echo enable multiple workspaces: applied
\else
ROLLBACK;
\echo enable multiple workspaces: dry run, rolled back
\endif
