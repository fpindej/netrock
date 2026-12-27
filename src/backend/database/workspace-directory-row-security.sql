-- Workspace directory row security, version 1.
--
-- Forces row security on the auth workspace directory tables. Run it as the role that owns them, after
-- migrations, in one session that stops at the first error (for a NOLOGIN owner, SET ROLE to it first):
--
--     psql -X -v ON_ERROR_STOP=1 -f workspace-directory-row-security.sql
--
-- The owner preparation command applies this file after migrations. The SQL itself does not create
-- roles, grant privileges or verify the runtime login. A superuser or BYPASSRLS login ignores these policies. FORCE
-- also restricts the owner, but an owner can drop or disable them, so the runtime login must not own the tables.
--
-- The file runs in one transaction and changes nothing unless every check passes. It refuses to run when a table
-- is missing, when the current role does not own every table, or when any other permissive policy remains on these
-- tables. Only policies marked with this version may be replaced. A name collision stops the installation.
-- Additional restrictive policies stay in place.
--
-- Scope: a transaction sets one of app.tenant_id, app.account_id, app.platform_directory or app.support_grant with
-- set_config(..., true). Missing and competing scopes hide all rows. The third scope is only for
-- operator reads of workspace and offer metadata inside a read-only transaction. The fourth is only for aggregate
-- diagnostics under one open platform support grant, also read-only, and reaches only that grant's workspace row and
-- memberships. It never opens roles, grants, offers, invitations, workspace audit or assistant data.
--
-- The support policies read auth."WorkspaceSupportGrants", a platform table with a one-way close policy, so apply this file
-- after the migration that creates it.

BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';

-- Resolve and lock the complete set before checking ownership or replacing a policy. Missing tables abort here.
LOCK TABLE auth."Workspaces", auth."WorkspaceMemberships", auth."WorkspaceRoles",
    auth."WorkspaceRoleAssignments", auth."WorkspaceRolePermissions", auth."WorkspaceOwnerOffers",
    auth."WorkspaceSupportGrants" IN ACCESS EXCLUSIVE MODE;

DO $$
DECLARE
    foreign_owned text;
    installed record;
BEGIN
    SELECT string_agg(c.relname, ', ' ORDER BY c.relname) INTO foreign_owned
    FROM pg_catalog.pg_class c
    WHERE c.relnamespace = 'auth'::pg_catalog.regnamespace
      AND c.relname IN ('Workspaces', 'WorkspaceMemberships', 'WorkspaceRoles', 'WorkspaceRoleAssignments',
                        'WorkspaceRolePermissions', 'WorkspaceOwnerOffers', 'WorkspaceSupportGrants')
      AND c.relowner <> (SELECT r.oid FROM pg_catalog.pg_roles r WHERE r.rolname = current_user);
    IF foreign_owned IS NOT NULL THEN
        RAISE EXCEPTION 'Run this file as the owner of every workspace directory table. Not owned by %: %.',
            current_user, foreign_owned USING ERRCODE = 'insufficient_privilege';
    END IF;

    -- Child tables have their own permissions and can be queried directly. This installer covers plain tables.
    IF EXISTS (
        SELECT 1 FROM pg_catalog.pg_class c
        WHERE c.relnamespace = 'auth'::pg_catalog.regnamespace
          AND c.relname IN ('Workspaces', 'WorkspaceMemberships', 'WorkspaceRoles', 'WorkspaceRoleAssignments',
                            'WorkspaceRolePermissions', 'WorkspaceOwnerOffers', 'WorkspaceSupportGrants')
          AND (c.relkind <> 'r' OR EXISTS (
              SELECT 1 FROM pg_catalog.pg_inherits i WHERE c.oid IN (i.inhparent, i.inhrelid)))
    ) THEN
        RAISE EXCEPTION 'Workspace directory policies require ordinary tables without inheritance.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- A restrictive policy or a policy from another version must never be silently replaced.
    FOR installed IN
        SELECT c.relname, p.polname, p.polpermissive, pg_catalog.obj_description(p.oid, 'pg_policy') AS marker
        FROM pg_catalog.pg_policy p
        JOIN pg_catalog.pg_class c ON c.oid = p.polrelid
        WHERE c.relnamespace = 'auth'::pg_catalog.regnamespace
          AND c.relname IN ('Workspaces', 'WorkspaceMemberships', 'WorkspaceRoles', 'WorkspaceRoleAssignments',
                            'WorkspaceRolePermissions', 'WorkspaceOwnerOffers', 'WorkspaceSupportGrants')
        ORDER BY c.relname, p.polname
    LOOP
        IF (installed.relname::text, installed.polname::text) IN (
            ('WorkspaceSupportGrants', 'support_read'), ('WorkspaceSupportGrants', 'support_start'),
            ('WorkspaceSupportGrants', 'support_end'),
            ('Workspaces', 'platform_catalog'), ('WorkspaceOwnerOffers', 'platform_catalog'),
            ('Workspaces', 'tenant_scope'), ('Workspaces', 'account_member'),
            ('WorkspaceMemberships', 'tenant_scope'), ('WorkspaceMemberships', 'account_read'),
            ('WorkspaceMemberships', 'account_lock'), ('WorkspaceMemberships', 'account_leave'),
            ('WorkspaceRoles', 'tenant_scope'), ('WorkspaceRoleAssignments', 'tenant_scope'),
            ('WorkspaceRolePermissions', 'tenant_scope'),
            ('WorkspaceOwnerOffers', 'tenant_scope'), ('WorkspaceOwnerOffers', 'account_read'),
            ('Workspaces', 'support_diagnostics'), ('WorkspaceMemberships', 'support_diagnostics')) THEN
            IF NOT installed.polpermissive OR installed.marker IS DISTINCT FROM 'workspace-directory-row-security v1' THEN
                RAISE EXCEPTION 'Refusing to replace policy % on auth.%.', installed.polname, installed.relname
                    USING ERRCODE = 'object_not_in_prerequisite_state';
            END IF;
            EXECUTE pg_catalog.format('DROP POLICY %I ON auth.%I', installed.polname, installed.relname);
        ELSIF installed.polpermissive THEN
            RAISE EXCEPTION 'Unexpected permissive policy % would widen workspace directory access.',
                pg_catalog.format('%I on auth.%I', installed.polname, installed.relname)
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
    END LOOP;
END $$;

-- The runtime can change only the three end fields. It may close an open grant exactly once. A start or end instant
-- must be database time of the writing transaction: no earlier than its start and no later than the writing statement,
-- so an application clock can neither post-date a start (which would extend the deadline) nor back- or post-date an
-- end. Together with CK_WorkspaceSupportGrant_End, an expiry can only be recorded once the deadline has passed.
ALTER TABLE auth."WorkspaceSupportGrants" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceSupportGrants" FORCE ROW LEVEL SECURITY;
CREATE POLICY support_read ON auth."WorkspaceSupportGrants" FOR SELECT USING (true);
CREATE POLICY support_start ON auth."WorkspaceSupportGrants" FOR INSERT
    WITH CHECK ("EndedAt" IS NULL
        AND "StartedAt" >= pg_catalog.transaction_timestamp() AND "StartedAt" <= pg_catalog.statement_timestamp());
CREATE POLICY support_end ON auth."WorkspaceSupportGrants" FOR UPDATE
    USING ("EndedAt" IS NULL)
    WITH CHECK ("EndedAt" IS NOT NULL AND "EndReason" IS NOT NULL
        AND "EndedAt" >= pg_catalog.transaction_timestamp() AND "EndedAt" <= pg_catalog.statement_timestamp());
COMMENT ON POLICY support_read ON auth."WorkspaceSupportGrants" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY support_start ON auth."WorkspaceSupportGrants" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY support_end ON auth."WorkspaceSupportGrants" IS 'workspace-directory-row-security v1';

-- Membership policies never read Workspaces, so the one-way EXISTS in account_member cannot recurse. The CASE
-- guards keep a cast from running when the other setting is present.

ALTER TABLE auth."Workspaces" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."Workspaces" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON auth."Workspaces"
    USING ("Id" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                            AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                            AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                       THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END)
    WITH CHECK ("Id" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                 AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                 AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                            THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);
CREATE POLICY account_member ON auth."Workspaces" FOR SELECT
    USING (EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                   WHERE m."TenantId" = "Workspaces"."Id"
                     AND m."UserId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                                                AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                                AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                           THEN NULLIF(pg_catalog.current_setting('app.account_id', true), '')::pg_catalog.uuid END));

ALTER TABLE auth."WorkspaceMemberships" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceMemberships" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON auth."WorkspaceMemberships"
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END)
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);
CREATE POLICY account_read ON auth."WorkspaceMemberships" FOR SELECT
    USING ("UserId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                           THEN NULLIF(pg_catalog.current_setting('app.account_id', true), '')::pg_catalog.uuid END);
-- Lets the account deletion guard lock every own membership with FOR UPDATE; WITH CHECK (false) refuses every update.
CREATE POLICY account_lock ON auth."WorkspaceMemberships" FOR UPDATE
    USING ("UserId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                           THEN NULLIF(pg_catalog.current_setting('app.account_id', true), '')::pg_catalog.uuid END)
    WITH CHECK (false);
CREATE POLICY account_leave ON auth."WorkspaceMemberships" FOR DELETE
    USING ("UserId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                           THEN NULLIF(pg_catalog.current_setting('app.account_id', true), '')::pg_catalog.uuid END
           AND NOT "Owner");

ALTER TABLE auth."WorkspaceRoles" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceRoles" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON auth."WorkspaceRoles"
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END)
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);

ALTER TABLE auth."WorkspaceRoleAssignments" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceRoleAssignments" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON auth."WorkspaceRoleAssignments"
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END)
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);

ALTER TABLE auth."WorkspaceRolePermissions" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceRolePermissions" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_scope ON auth."WorkspaceRolePermissions"
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END)
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);

ALTER TABLE auth."WorkspaceOwnerOffers" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceOwnerOffers" FORCE ROW LEVEL SECURITY;
-- Ordinary workspace queries must not see pending nominations. Operator decisions bind
-- 'nominate'. Redemption may only lock, read and consume the exact offer resolved from the inbox.
CREATE POLICY tenant_scope ON auth."WorkspaceOwnerOffers"
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND (pg_catalog.current_setting('app.owner_offer', true) = 'nominate'
                OR pg_catalog.current_setting('app.owner_offer', true) = "Id"::pg_catalog.text
                OR (pg_catalog.current_setting('transaction_read_only') = 'on'
                    AND pg_catalog.current_setting('app.owner_offer', true) = 'transfers' AND "Kind" = 'Transfer')))
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
                AND pg_catalog.current_setting('app.owner_offer', true) = 'nominate');

CREATE POLICY account_read ON auth."WorkspaceOwnerOffers" FOR SELECT
    USING ("UserId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                           THEN NULLIF(pg_catalog.current_setting('app.account_id', true), '')::pg_catalog.uuid END);

-- Version marker for later drift checks.
-- The platform directory is read-only and has no access to memberships, roles or grants.
CREATE POLICY platform_catalog ON auth."Workspaces" FOR SELECT
    USING (pg_catalog.current_setting('transaction_read_only') = 'on'
       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '')::pg_catalog.uuid IS NOT NULL
       AND NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.owner_offer', true), '') IS NULL);
COMMENT ON POLICY platform_catalog ON auth."Workspaces" IS 'workspace-directory-row-security v1';
CREATE POLICY platform_catalog ON auth."WorkspaceOwnerOffers" FOR SELECT
    USING (pg_catalog.current_setting('transaction_read_only') = 'on'
       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '')::pg_catalog.uuid IS NOT NULL
       AND NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.owner_offer', true), '') IS NULL
       AND "Kind" <> 'Transfer');
COMMENT ON POLICY platform_catalog ON auth."WorkspaceOwnerOffers" IS 'workspace-directory-row-security v1';

-- Support diagnostics are read-only and exclude every other scope. A pending workspace stays hidden. The membership
-- policy never reads Workspaces, so neither support policy can recurse through account_member. PostgreSQL checks expiry at statement start.
-- The application also checks the holder, session and deadline in the same snapshot before binding.
CREATE POLICY support_diagnostics ON auth."Workspaces" FOR SELECT
    USING (pg_catalog.current_setting('transaction_read_only') = 'on'
       AND NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.owner_offer', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.invitation_owner', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.invitation', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.history_membership_id', true), '') IS NULL
       AND "Status" <> 'Pending'
       AND "Id" = (SELECT g."TenantId" FROM auth."WorkspaceSupportGrants" g
                   WHERE g."Id" = NULLIF(pg_catalog.current_setting('app.support_grant', true), '')::pg_catalog.uuid
                     AND g."EndedAt" IS NULL AND g."ExpiresAt" > pg_catalog.statement_timestamp()));
COMMENT ON POLICY support_diagnostics ON auth."Workspaces" IS 'workspace-directory-row-security v1';
CREATE POLICY support_diagnostics ON auth."WorkspaceMemberships" FOR SELECT
    USING (pg_catalog.current_setting('transaction_read_only') = 'on'
       AND NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.owner_offer', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.invitation_owner', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.invitation', true), '') IS NULL
       AND NULLIF(pg_catalog.current_setting('app.history_membership_id', true), '') IS NULL
       AND "TenantId" = (SELECT g."TenantId" FROM auth."WorkspaceSupportGrants" g
                         WHERE g."Id" = NULLIF(pg_catalog.current_setting('app.support_grant', true), '')::pg_catalog.uuid
                           AND g."EndedAt" IS NULL AND g."ExpiresAt" > pg_catalog.statement_timestamp()));
COMMENT ON POLICY support_diagnostics ON auth."WorkspaceMemberships" IS 'workspace-directory-row-security v1';

COMMENT ON POLICY tenant_scope ON auth."Workspaces" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY account_member ON auth."Workspaces" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY tenant_scope ON auth."WorkspaceMemberships" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY account_read ON auth."WorkspaceMemberships" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY account_lock ON auth."WorkspaceMemberships" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY account_leave ON auth."WorkspaceMemberships" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY tenant_scope ON auth."WorkspaceOwnerOffers" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY account_read ON auth."WorkspaceOwnerOffers" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY tenant_scope ON auth."WorkspaceRoles" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY tenant_scope ON auth."WorkspaceRoleAssignments" IS 'workspace-directory-row-security v1';
COMMENT ON POLICY tenant_scope ON auth."WorkspaceRolePermissions" IS 'workspace-directory-row-security v1';

COMMIT;
