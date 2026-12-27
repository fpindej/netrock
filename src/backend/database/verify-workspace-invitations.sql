-- Verify workspace invitation policy v1 as the actual runtime login, on a fresh connection after migrations.
-- Run with psql -X -v ON_ERROR_STOP=1 after verify-workspace-directory.sql, which checks the login itself.
-- Never use SET ROLE to simulate this login. No data reads, grants or repairs.
BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';

DO $verify$
DECLARE
    runtime oid := current_user::regrole;
    -- Exact pg_get_expr output with the fixed search path, shared with the directory contract. Do not normalize
    -- whitespace inside literals or trust policy names and comments alone. Review new PostgreSQL versions on upgrade.
    tenant_key text := $expr$CASE
    WHEN ((NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.tenant_id'::text, true), ''::text))::uuid
    ELSE NULL::uuid
END$expr$;
    account_key text := $expr$CASE
    WHEN ((NULLIF(current_setting('app.tenant_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.account_id'::text, true), ''::text))::uuid
    ELSE NULL::uuid
END$expr$;
    owner_bound text := $expr$(EXISTS ( SELECT 1
   FROM auth."WorkspaceMemberships" m
  WHERE ((m."TenantId" = "WorkspaceInvitations"."TenantId") AND m."Owner" AND (NOT m."Suspended") AND ((m."Id")::text = current_setting('app.invitation_owner'::text, true)))))$expr$;
    redemption text := $expr$(("Id")::text = current_setting('app.invitation'::text, true))$expr$;
    tenant text := '("TenantId" =' || chr(10) || tenant_key || ')';
    bound text := '(' || tenant || ' AND (' || owner_bound || ' OR ' || redemption || '))';
    invalid text;
BEGIN
    IF current_user <> session_user OR current_setting('row_security') <> 'on'
       OR EXISTS (SELECT 1 FROM pg_roles WHERE oid = runtime AND (rolsuper OR rolbypassrls OR rolinherit))
       OR NOT has_schema_privilege(runtime, 'auth', 'USAGE') THEN
        RAISE EXCEPTION 'A direct, restricted workspace invitation runtime login is required.'
            USING ERRCODE = 'insufficient_privilege';
    END IF;
    IF nullif(current_setting('app.history_purge_days', true), '') IS NOT NULL
       OR nullif(current_setting('app.invitation_owner', true), '') IS NOT NULL
       OR nullif(current_setting('app.invitation', true), '') IS NOT NULL THEN
        RAISE EXCEPTION 'Workspace invitation verification requires an unscoped connection.';
    END IF;

    -- Keep schema changes from racing the catalog checks. DML can continue.
    LOCK TABLE auth."WorkspaceInvitations" IN ACCESS SHARE MODE;

    SELECT c.relname INTO invalid
    FROM pg_class c
    WHERE c.oid = 'auth."WorkspaceInvitations"'::regclass
      AND (c.relkind <> 'r' OR c.relowner = runtime
       OR c.relowner <> (SELECT relowner FROM pg_class WHERE oid = 'auth."Workspaces"'::regclass)
       OR EXISTS (SELECT 1 FROM pg_inherits WHERE c.oid IN (inhparent, inhrelid))
       OR NOT (c.relrowsecurity AND c.relforcerowsecurity AND row_security_active(c.oid))
       OR NOT (has_table_privilege(runtime, c.oid, 'SELECT') AND has_table_privilege(runtime, c.oid, 'INSERT')
           AND has_table_privilege(runtime, c.oid, 'UPDATE') AND has_table_privilege(runtime, c.oid, 'DELETE'))
       OR has_table_privilege(runtime, c.oid, 'TRUNCATE') OR has_table_privilege(runtime, c.oid, 'REFERENCES')
       OR has_table_privilege(runtime, c.oid, 'TRIGGER')
       OR EXISTS (SELECT 1 FROM aclexplode(c.relacl) a WHERE a.grantee = 0 OR
           (a.grantee = runtime AND (a.is_grantable OR a.privilege_type NOT IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE'))))
       OR EXISTS (SELECT 1 FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) column_grant
                  WHERE attr.attrelid = c.oid AND column_grant.grantee IN (0, runtime)));
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Unsafe workspace invitation ownership, grants or row security.';
    END IF;

    -- An invitation ID resolves to one workspace, one address has one invitation per workspace, the issuing
    -- membership and granted role belong to the invitation's own workspace, and the recipient is only unbound.
    IF NOT EXISTS (
        SELECT FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        WHERE i.indrelid = 'auth."WorkspaceInvitations"'::regclass AND a.attname = 'Id'
          AND i.indisvalid AND i.indisunique AND i.indimmediate AND i.indnkeyatts = 1 AND i.indpred IS NULL
          AND i.indexprs IS NULL
    ) OR NOT EXISTS (
        SELECT FROM pg_index i
        WHERE i.indrelid = 'auth."WorkspaceInvitations"'::regclass
          AND i.indisvalid AND i.indisunique AND i.indimmediate AND i.indpred IS NULL AND i.indexprs IS NULL
          AND i.indnkeyatts = 2
          AND (SELECT array_agg(a.attname::text ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY k(attnum, ord)
               JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum)
              = ARRAY['TenantId', 'NormalizedEmail']
    ) OR NOT EXISTS (
        SELECT FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceInvitations"'::regclass AND k.contype = 'f' AND k.convalidated
          AND pg_get_constraintdef(k.oid) =
              'FOREIGN KEY ("TenantId", "InviterMembershipId") REFERENCES auth."WorkspaceMemberships"("TenantId", "Id") ON DELETE CASCADE'
    ) OR NOT EXISTS (
        SELECT FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceInvitations"'::regclass AND k.contype = 'f' AND k.convalidated
          AND pg_get_constraintdef(k.oid) =
              'FOREIGN KEY ("TenantId", "RoleId") REFERENCES auth."WorkspaceRoles"("TenantId", "Id") ON DELETE CASCADE'
    ) OR NOT EXISTS (
        -- Deleting the recipient unbinds, never removes, so owners cannot observe the deletion.
        SELECT FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceInvitations"'::regclass AND k.contype = 'f' AND k.convalidated
          AND pg_get_constraintdef(k.oid) =
              'FOREIGN KEY ("RecipientUserId") REFERENCES auth."Users"("Id") ON DELETE SET NULL'
    ) THEN
        RAISE EXCEPTION 'Missing workspace invitation safeguards. Check workspace migrations.';
    END IF;

    -- Every policy, restrictive ones included, must be exactly the managed set: a restrictive policy could hide a
    -- pending invitation from the duplicate check or an owner from the issuing check.
    WITH expected(policy, cmd, using_expr, check_expr) AS (
        VALUES ('tenant_read', 'r', bound, NULL),
               ('tenant_lock', 'w', bound, 'false'),
               ('tenant_remove', 'd', bound, NULL),
               ('owner_issue', 'a', NULL, '(' || tenant || ' AND ' || owner_bound || ')'),
               ('account_read', 'r', '("RecipientUserId" =' || chr(10) || account_key || ')', NULL)
    ), installed AS (
        SELECT p.polname::text AS policy, p.polcmd::text AS cmd, p.polpermissive,
            pg_get_expr(p.polqual, p.polrelid) AS using_expr, pg_get_expr(p.polwithcheck, p.polrelid) AS check_expr,
            p.polroles AS roles, obj_description(p.oid, 'pg_policy') AS marker
        FROM pg_policy p
        WHERE p.polrelid = 'auth."WorkspaceInvitations"'::regclass
    )
    SELECT string_agg(policy, ', ' ORDER BY policy) INTO invalid
    FROM expected e FULL JOIN installed i USING (policy)
    WHERE NOT i.polpermissive OR e.cmd IS DISTINCT FROM i.cmd OR e.using_expr IS DISTINCT FROM i.using_expr
       OR e.check_expr IS DISTINCT FROM i.check_expr OR i.roles IS DISTINCT FROM ARRAY[0::oid]
       OR i.marker IS DISTINCT FROM 'workspace-invitation-row-security v1';
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Missing, unexpected or changed workspace invitation policies: %.', invalid;
    END IF;
    RAISE NOTICE 'Workspace invitation verification v1 passed.';
END
$verify$;

COMMIT;
