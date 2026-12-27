-- Workspace audit row security, version 1.
--
-- Forces row security on audit."WorkspaceAuditEvents". Run it as the role that owns the table, after migrations, in
-- one session that stops at the first error (for a NOLOGIN owner, SET ROLE to it first):
--
--     psql -X -v ON_ERROR_STOP=1 -f workspace-audit-row-security.sql
--
-- The owner preparation command applies this file after the workspace directory artifact and then grants the runtime
-- login SELECT and INSERT only. The SQL itself does not create roles, grant privileges or verify the runtime login.
-- A superuser or BYPASSRLS login ignores these policies, and an owner can drop them, so the runtime login must not own
-- the table.
--
-- The file runs in one transaction and changes nothing unless every check passes. It refuses to run when the table is
-- missing, when the current role does not own it, or when any other permissive policy remains on it. Only policies
-- marked with this version may be replaced. Additional restrictive policies stay in place.
--
-- Scope: receipts are visible and appendable only while a transaction sets app.tenant_id, never app.account_id, with
-- set_config(..., true). There is no UPDATE or DELETE policy: a receipt is immutable even for a forced owner session.

BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';

-- Resolve and lock the table before checking ownership or replacing a policy. A missing table aborts here.
LOCK TABLE audit."WorkspaceAuditEvents" IN ACCESS EXCLUSIVE MODE;

DO $$
DECLARE
    installed record;
BEGIN
    IF (SELECT c.relowner FROM pg_catalog.pg_class c WHERE c.oid = 'audit."WorkspaceAuditEvents"'::pg_catalog.regclass)
       <> (SELECT r.oid FROM pg_catalog.pg_roles r WHERE r.rolname = current_user) THEN
        RAISE EXCEPTION 'Run this file as the owner of audit."WorkspaceAuditEvents", not %.', current_user
            USING ERRCODE = 'insufficient_privilege';
    END IF;

    IF EXISTS (
        SELECT 1 FROM pg_catalog.pg_class c
        WHERE c.oid = 'audit."WorkspaceAuditEvents"'::pg_catalog.regclass
          AND (c.relkind <> 'r' OR EXISTS (
              SELECT 1 FROM pg_catalog.pg_inherits i WHERE c.oid IN (i.inhparent, i.inhrelid)))
    ) THEN
        RAISE EXCEPTION 'Workspace audit policies require an ordinary table without inheritance.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- A restrictive policy or a policy from another version must never be silently replaced.
    FOR installed IN
        SELECT p.polname, p.polpermissive, pg_catalog.obj_description(p.oid, 'pg_policy') AS marker
        FROM pg_catalog.pg_policy p
        WHERE p.polrelid = 'audit."WorkspaceAuditEvents"'::pg_catalog.regclass
        ORDER BY p.polname
    LOOP
        IF installed.polname::text IN ('tenant_read', 'tenant_append') THEN
            IF NOT installed.polpermissive OR installed.marker IS DISTINCT FROM 'workspace-audit-row-security v1' THEN
                RAISE EXCEPTION 'Refusing to replace policy % on audit.WorkspaceAuditEvents.', installed.polname
                    USING ERRCODE = 'object_not_in_prerequisite_state';
            END IF;
            EXECUTE pg_catalog.format('DROP POLICY %I ON audit."WorkspaceAuditEvents"', installed.polname);
        ELSIF installed.polpermissive THEN
            RAISE EXCEPTION 'Unexpected permissive policy % would widen workspace audit access.',
                pg_catalog.format('%I on audit."WorkspaceAuditEvents"', installed.polname)
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
    END LOOP;
END $$;

-- The same tenant key as the workspace directory: null, and so no rows, unless only app.tenant_id is set.
ALTER TABLE audit."WorkspaceAuditEvents" ENABLE ROW LEVEL SECURITY;
ALTER TABLE audit."WorkspaceAuditEvents" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_read ON audit."WorkspaceAuditEvents" FOR SELECT
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);
CREATE POLICY tenant_append ON audit."WorkspaceAuditEvents" FOR INSERT
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END);

-- Version marker for later drift checks.
COMMENT ON POLICY tenant_read ON audit."WorkspaceAuditEvents" IS 'workspace-audit-row-security v1';
COMMENT ON POLICY tenant_append ON audit."WorkspaceAuditEvents" IS 'workspace-audit-row-security v1';

COMMIT;
