-- Verify assistant funding row security v1 as the actual runtime login, on a fresh connection after migrations.
-- Run with psql -X -v ON_ERROR_STOP=1 after verify-workspace-directory.sql, which checks the login itself.
-- Never use SET ROLE to simulate this login. No data reads, grants or repairs.
BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';

DO $verify$
DECLARE
    runtime oid := current_user::regrole;
    -- Exact pg_get_expr output with the fixed search path, shared with the directory contract.
    tenant_key text := $expr$CASE
    WHEN ((NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.tenant_id'::text, true), ''::text))::uuid
    ELSE NULL::uuid
END$expr$;
    predicate text := '("TenantId" =' || chr(10) || tenant_key || ')';
    invalid text;
    target regclass;
BEGIN
    IF current_user <> session_user OR current_setting('row_security') <> 'on'
       OR EXISTS (SELECT 1 FROM pg_roles WHERE oid = runtime AND (rolsuper OR rolbypassrls OR rolinherit))
       OR NOT has_schema_privilege(runtime, 'auth', 'USAGE') THEN
        RAISE EXCEPTION 'A direct, restricted assistant funding runtime login is required.' USING ERRCODE = 'insufficient_privilege';
    END IF;

    LOCK TABLE auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage" IN ACCESS SHARE MODE;
    FOREACH target IN ARRAY ARRAY['auth."AssistantWorkspaceKeys"'::regclass, 'auth."AssistantFundingUsage"'::regclass]
    LOOP
        SELECT c.relname INTO invalid
        FROM pg_class c
        WHERE c.oid = target
          AND (c.relkind <> 'r' OR c.relowner = runtime
           OR c.relowner <> (SELECT relowner FROM pg_class WHERE oid = 'auth."Workspaces"'::regclass)
           OR EXISTS (SELECT 1 FROM pg_inherits WHERE c.oid IN (inhparent, inhrelid))
           OR NOT (c.relrowsecurity AND c.relforcerowsecurity AND row_security_active(c.oid))
           OR NOT (has_table_privilege(runtime, c.oid, 'SELECT') AND has_table_privilege(runtime, c.oid, 'INSERT'))
           OR NOT has_table_privilege(runtime, c.oid, 'UPDATE') OR has_table_privilege(runtime, c.oid, 'DELETE')
           OR has_table_privilege(runtime, c.oid, 'TRUNCATE') OR has_table_privilege(runtime, c.oid, 'REFERENCES')
           OR has_table_privilege(runtime, c.oid, 'TRIGGER')
           OR EXISTS (SELECT 1 FROM aclexplode(c.relacl) a WHERE a.grantee = 0 OR
               (a.grantee = runtime AND (a.is_grantable OR a.privilege_type NOT IN ('SELECT', 'INSERT', 'UPDATE'))))
           OR EXISTS (SELECT 1 FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) column_grant
                      WHERE attr.attrelid = c.oid AND column_grant.grantee IN (0, runtime))
           OR has_any_column_privilege(runtime, c.oid, 'REFERENCES'));
        IF invalid IS NOT NULL THEN
            RAISE EXCEPTION 'Unsafe assistant funding ownership, grants or row security.';
        END IF;

        -- Require exactly three permissive policies.
        WITH expected(policy, cmd, using_expr, check_expr) AS (
            VALUES ('tenant_read', 'r', predicate, NULL), ('tenant_insert', 'a', NULL, predicate),
                   ('tenant_update', 'w', predicate, predicate)
        ), installed AS (
            SELECT p.polname::text AS policy, p.polcmd::text AS cmd,
                pg_get_expr(p.polqual, p.polrelid) AS using_expr, pg_get_expr(p.polwithcheck, p.polrelid) AS check_expr,
                p.polroles AS roles, p.polpermissive, obj_description(p.oid, 'pg_policy') AS marker
            FROM pg_policy p
            WHERE p.polrelid = target
        )
        SELECT string_agg(policy, ', ' ORDER BY policy) INTO invalid
        FROM expected e FULL JOIN installed i USING (policy)
        WHERE NOT i.polpermissive OR e.cmd IS DISTINCT FROM i.cmd OR e.using_expr IS DISTINCT FROM i.using_expr
           OR e.check_expr IS DISTINCT FROM i.check_expr OR i.roles IS DISTINCT FROM ARRAY[0::oid]
           OR i.marker IS DISTINCT FROM 'assistant-funding-row-security v1';
        IF invalid IS NOT NULL THEN
            RAISE EXCEPTION 'Missing, unexpected or changed assistant funding row policies: %.', invalid;
        END IF;
    END LOOP;
    RAISE NOTICE 'Assistant funding verification v1 passed.';
END
$verify$;
COMMIT;
