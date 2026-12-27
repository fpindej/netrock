-- Workspace invitation row security, version 1.
--
-- Forces row security on auth."WorkspaceInvitations". Run it as the role that owns the table, after migrations and
-- after workspace-directory-row-security.sql, in one session that stops at the first error (for a NOLOGIN owner,
-- SET ROLE to it first):
--
--     psql -X -v ON_ERROR_STOP=1 -f workspace-invitation-row-security.sql
--
-- The owner preparation command applies this file after the workspace audit artifact. The SQL itself does not create
-- roles, grant privileges or verify the runtime login. A superuser or BYPASSRLS login ignores these policies, and an
-- owner can drop them, so the runtime login must not own the table.
--
-- The file runs in one transaction and changes nothing unless every check passes. It refuses to run when the table is
-- missing, when the current role does not own it, or when any other policy, permissive or restrictive, remains on it.
-- Only policies marked with this version may be replaced. The runtime verifier refuses the same set: a restrictive
-- policy could hide a pending invitation from the duplicate check or from the unbinding on membership removal, or an
-- owner from the issuing check, so it must be dropped before this file runs.
--
-- Scope: pending invitations are invisible to ordinary workspace work. A workspace transaction (app.tenant_id only)
-- sees them only while it also binds app.invitation_owner to an unsuspended owner membership of that workspace, which
-- only the owner workflow does after rechecking the owner under lock, or app.invitation to the exact invitation being
-- redeemed. Only the owner binding may insert. Nothing may update a row: the UPDATE policy exists so a bound
-- transaction can lock it. An account transaction (app.account_id only) reads only invitations bound to that account.

BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';

-- Resolve and lock the table before checking ownership or replacing a policy. A missing table aborts here.
LOCK TABLE auth."WorkspaceInvitations" IN ACCESS EXCLUSIVE MODE;

DO $$
DECLARE
    installed record;
BEGIN
    IF (SELECT c.relowner FROM pg_catalog.pg_class c WHERE c.oid = 'auth."WorkspaceInvitations"'::pg_catalog.regclass)
       <> (SELECT r.oid FROM pg_catalog.pg_roles r WHERE r.rolname = current_user) THEN
        RAISE EXCEPTION 'Run this file as the owner of auth."WorkspaceInvitations", not %.', current_user
            USING ERRCODE = 'insufficient_privilege';
    END IF;

    IF EXISTS (
        SELECT 1 FROM pg_catalog.pg_class c
        WHERE c.oid = 'auth."WorkspaceInvitations"'::pg_catalog.regclass
          AND (c.relkind <> 'r' OR EXISTS (
              SELECT 1 FROM pg_catalog.pg_inherits i WHERE c.oid IN (i.inhparent, i.inhrelid)))
    ) THEN
        RAISE EXCEPTION 'Workspace invitation policies require an ordinary table without inheritance.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- A restrictive policy or a policy from another version must never be silently replaced, and no unmanaged policy,
    -- permissive or restrictive, may stay next to the managed set.
    FOR installed IN
        SELECT p.polname, p.polpermissive, pg_catalog.obj_description(p.oid, 'pg_policy') AS marker
        FROM pg_catalog.pg_policy p
        WHERE p.polrelid = 'auth."WorkspaceInvitations"'::pg_catalog.regclass
        ORDER BY p.polname
    LOOP
        IF installed.polname::text IN ('tenant_read', 'tenant_lock', 'tenant_remove', 'owner_issue', 'account_read') THEN
            IF NOT installed.polpermissive
               OR installed.marker IS DISTINCT FROM 'workspace-invitation-row-security v1' THEN
                RAISE EXCEPTION 'Refusing to replace policy % on auth.WorkspaceInvitations.', installed.polname
                    USING ERRCODE = 'object_not_in_prerequisite_state';
            END IF;
            EXECUTE pg_catalog.format('DROP POLICY %I ON auth."WorkspaceInvitations"', installed.polname);
        ELSIF installed.polpermissive THEN
            RAISE EXCEPTION 'Unexpected permissive policy % would widen workspace invitation access.',
                pg_catalog.format('%I on auth."WorkspaceInvitations"', installed.polname)
                USING ERRCODE = 'object_not_in_prerequisite_state';
        ELSE
            RAISE EXCEPTION 'Unexpected restrictive policy % could hide workspace invitations from their checks.',
                pg_catalog.format('%I on auth."WorkspaceInvitations"', installed.polname)
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
    END LOOP;
END $$;

-- The tenant and account keys match the workspace directory: each is null, and so matches no row, unless its own
-- setting is the only one set. The owner check reads memberships through their own tenant policy, which never reads
-- invitations, so it cannot recurse. Text comparisons keep a malformed setting from raising a cast error.
ALTER TABLE auth."WorkspaceInvitations" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceInvitations" FORCE ROW LEVEL SECURITY;
CREATE POLICY tenant_read ON auth."WorkspaceInvitations" FOR SELECT
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND (EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                        WHERE m."TenantId" = "WorkspaceInvitations"."TenantId" AND m."Owner" AND NOT m."Suspended"
                          AND m."Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation_owner', true))
                OR "Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation', true)));
CREATE POLICY tenant_lock ON auth."WorkspaceInvitations" FOR UPDATE
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND (EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                        WHERE m."TenantId" = "WorkspaceInvitations"."TenantId" AND m."Owner" AND NOT m."Suspended"
                          AND m."Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation_owner', true))
                OR "Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation', true)))
    WITH CHECK (false);
CREATE POLICY tenant_remove ON auth."WorkspaceInvitations" FOR DELETE
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND (EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                        WHERE m."TenantId" = "WorkspaceInvitations"."TenantId" AND m."Owner" AND NOT m."Suspended"
                          AND m."Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation_owner', true))
                OR "Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation', true)));
CREATE POLICY owner_issue ON auth."WorkspaceInvitations" FOR INSERT
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
                AND EXISTS (SELECT 1 FROM auth."WorkspaceMemberships" m
                            WHERE m."TenantId" = "WorkspaceInvitations"."TenantId" AND m."Owner" AND NOT m."Suspended"
                              AND m."Id"::pg_catalog.text = pg_catalog.current_setting('app.invitation_owner', true)));
CREATE POLICY account_read ON auth."WorkspaceInvitations" FOR SELECT
    USING ("RecipientUserId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                    THEN NULLIF(pg_catalog.current_setting('app.account_id', true), '')::pg_catalog.uuid END);

-- Version marker for later drift checks.
COMMENT ON POLICY tenant_read ON auth."WorkspaceInvitations" IS 'workspace-invitation-row-security v1';
COMMENT ON POLICY tenant_lock ON auth."WorkspaceInvitations" IS 'workspace-invitation-row-security v1';
COMMENT ON POLICY tenant_remove ON auth."WorkspaceInvitations" IS 'workspace-invitation-row-security v1';
COMMENT ON POLICY owner_issue ON auth."WorkspaceInvitations" IS 'workspace-invitation-row-security v1';
COMMENT ON POLICY account_read ON auth."WorkspaceInvitations" IS 'workspace-invitation-row-security v1';

COMMIT;
