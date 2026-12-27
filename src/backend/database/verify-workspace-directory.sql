-- Verify directory policy v1 as the actual runtime login, on a fresh connection after migrations.
-- Run with psql -X -v ON_ERROR_STOP=1. Never use SET ROLE to simulate this login.
-- No data reads, grants or repairs. Run the owner installer separately to repair managed policies.
BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';

DO $verify$
DECLARE
    runtime oid := current_user::regrole;
    tables text[] := ARRAY['Workspaces', 'WorkspaceMemberships', 'WorkspaceRoles',
                           'WorkspaceRoleAssignments', 'WorkspaceRolePermissions', 'WorkspaceOwnerOffers'];
    -- Exact pg_get_expr output with the fixed search path. Do not normalize whitespace inside
    -- literals or trust policy names and comments alone. Review new PostgreSQL versions on upgrade.
    tenant_key text := $expr$CASE
    WHEN ((NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.tenant_id'::text, true), ''::text))::uuid
    ELSE NULL::uuid
END$expr$;
    account_key text := $expr$CASE
    WHEN ((NULLIF(current_setting('app.tenant_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.account_id'::text, true), ''::text))::uuid
    ELSE NULL::uuid
END$expr$;
    catalog_read text := $expr$((current_setting('transaction_read_only'::text) = 'on'::text) AND ((NULLIF(current_setting('app.platform_directory'::text, true), ''::text))::uuid IS NOT NULL) AND (NULLIF(current_setting('app.tenant_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.owner_offer'::text, true), ''::text) IS NULL))$expr$;
    transfer_read text := $expr$((current_setting('transaction_read_only'::text) = 'on'::text) AND (current_setting('app.owner_offer'::text, true) = 'transfers'::text) AND (("Kind")::text = 'Transfer'::text))$expr$;
    nomination text := $expr$(current_setting('app.owner_offer'::text, true) = 'nominate'::text)$expr$;
    redemption text := $expr$(current_setting('app.owner_offer'::text, true) = ("Id")::text)$expr$;
    member_read text := '("UserId" =' || chr(10) || account_key || ')';
    -- Read-only, no other scope, and only the workspace of one unended support grant.
    support_scope text := $expr$(current_setting('transaction_read_only'::text) = 'on'::text) AND (NULLIF(current_setting('app.tenant_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.owner_offer'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.invitation_owner'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.invitation'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.history_membership_id'::text, true), ''::text) IS NULL)$expr$;
    support_grant text := $expr$( SELECT g."TenantId"
   FROM auth."WorkspaceSupportGrants" g
  WHERE ((g."Id" = (NULLIF(current_setting('app.support_grant'::text, true), ''::text))::uuid) AND (g."EndedAt" IS NULL) AND (g."ExpiresAt" > statement_timestamp())))$expr$;
    account_workspaces text := $expr$(EXISTS ( SELECT 1
   FROM auth."WorkspaceMemberships" m
  WHERE ((m."TenantId" = "Workspaces"."Id") AND (m."UserId" =
        CASE
            WHEN ((NULLIF(current_setting('app.tenant_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.account_id'::text, true), ''::text))::uuid
            ELSE NULL::uuid
        END))))$expr$;
    invalid text;
BEGIN
    IF current_user <> session_user OR current_setting('row_security') <> 'on'
       OR NOT EXISTS (SELECT 1 FROM pg_roles WHERE oid = runtime AND rolcanlogin AND NOT
           (rolsuper OR rolbypassrls OR rolcreaterole OR rolcreatedb OR rolreplication OR rolinherit))
       OR EXISTS (SELECT 1 FROM pg_auth_members WHERE member = runtime)
       OR has_database_privilege(runtime, current_database(), 'CREATE')
       OR EXISTS (SELECT 1 FROM pg_namespace WHERE has_schema_privilege(runtime, oid, 'CREATE'))
       OR NOT has_schema_privilege(runtime, 'auth', 'USAGE') THEN
        RAISE EXCEPTION 'A direct, restricted directory runtime login is required.' USING ERRCODE = 'insufficient_privilege';
    END IF;
    IF nullif(current_setting('app.history_purge_days', true), '') IS NOT NULL
       OR nullif(current_setting('app.history_membership_id', true), '') IS NOT NULL
       OR nullif(current_setting('app.tenant_id', true), '') IS NOT NULL
       OR nullif(current_setting('app.account_id', true), '') IS NOT NULL
       OR nullif(current_setting('app.owner_offer', true), '') IS NOT NULL
       OR nullif(current_setting('app.support_grant', true), '') IS NOT NULL
       OR nullif(current_setting('app.directory_transaction', true), '') IS NOT NULL THEN
        RAISE EXCEPTION 'Directory verification requires an unscoped connection.';
    END IF;

    -- Keep schema changes from racing the catalog checks. DML can continue.
    LOCK TABLE auth."Workspaces", auth."WorkspaceMemberships", auth."WorkspaceRoles",
        auth."WorkspaceRoleAssignments", auth."WorkspaceRolePermissions", auth."WorkspaceOwnerOffers",
        auth."WorkspaceSupportGrants" IN ACCESS SHARE MODE;

    SELECT string_agg(t.name, ', ' ORDER BY t.name) INTO invalid
    FROM unnest(tables) t(name)
    LEFT JOIN pg_class c ON c.relnamespace = 'auth'::regnamespace AND c.relname = t.name
    WHERE c.oid IS NULL OR c.relkind <> 'r' OR c.relowner = runtime
       OR c.relowner <> (SELECT relowner FROM pg_class WHERE oid = 'auth."Workspaces"'::regclass)
       OR EXISTS (SELECT 1 FROM pg_inherits WHERE c.oid IN (inhparent, inhrelid))
       OR NOT (c.relrowsecurity AND c.relforcerowsecurity AND row_security_active(c.oid))
       OR NOT (has_table_privilege(runtime, c.oid, 'SELECT') AND has_table_privilege(runtime, c.oid, 'INSERT')
           AND has_table_privilege(runtime, c.oid, 'UPDATE') AND has_table_privilege(runtime, c.oid, 'DELETE'))
       OR EXISTS (SELECT 1 FROM aclexplode(c.relacl) a WHERE a.grantee = 0 OR
           (a.grantee = runtime AND (a.is_grantable OR a.privilege_type NOT IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE'))))
       OR EXISTS (SELECT 1 FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) column_grant
                  WHERE attr.attrelid = c.oid AND column_grant.grantee = 0)
       OR has_any_column_privilege(runtime, c.oid,
           'REFERENCES, SELECT WITH GRANT OPTION, INSERT WITH GRANT OPTION, UPDATE WITH GRANT OPTION');
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Unsafe directory ownership, grants or row security on %.', invalid;
    END IF;

    -- Only membership deletion may cascade to hidden assignments. A nomination ID must resolve to one workspace.
    IF NOT EXISTS (
        SELECT FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceRoleAssignments"'::regclass
          AND k.conname = 'FK_WorkspaceRoleAssignments_Role' AND k.convalidated
          AND pg_get_constraintdef(k.oid) =
              'FOREIGN KEY ("TenantId", "RoleId") REFERENCES auth."WorkspaceRoles"("TenantId", "Id") ON DELETE RESTRICT'
    ) OR NOT EXISTS (
        SELECT FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceRoleAssignments"'::regclass AND k.convalidated
          AND pg_get_constraintdef(k.oid) =
              'FOREIGN KEY ("TenantId", "MembershipId") REFERENCES auth."WorkspaceMemberships"("TenantId", "Id") ON DELETE CASCADE'
    ) OR NOT EXISTS (
        SELECT FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        WHERE i.indrelid = 'auth."WorkspaceOwnerOffers"'::regclass AND a.attname = 'Id'
          AND i.indisvalid AND i.indisunique AND i.indimmediate AND i.indnkeyatts = 1 AND i.indpred IS NULL
    ) OR EXISTS (
        SELECT required.definition FROM (VALUES
            ('FOREIGN KEY ("PlatformAuditId") REFERENCES audit."AuditEvents"("Id") ON DELETE RESTRICT'),
            ('FOREIGN KEY ("TenantId", "WorkspaceAuditId") REFERENCES audit."WorkspaceAuditEvents"("TenantId", "Id") ON DELETE RESTRICT'),
            ('FOREIGN KEY ("TenantId", "NominatingMembershipId") REFERENCES auth."WorkspaceMemberships"("TenantId", "Id") ON DELETE CASCADE'),
            ('FOREIGN KEY ("TenantId", "RecipientMembershipId") REFERENCES auth."WorkspaceMemberships"("TenantId", "Id") ON DELETE CASCADE')
        ) required(definition)
        EXCEPT
        SELECT pg_get_constraintdef(k.oid) FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceOwnerOffers"'::regclass AND k.convalidated
    ) OR EXISTS (
        -- The foreign keys are nullable by design. Each kind must generate exactly one non-null receipt ID.
        SELECT * FROM (VALUES
            ('PlatformAuditId', $expr$CASE WHEN (("Kind")::text <> 'Transfer'::text) THEN "Id" ELSE NULL::uuid END$expr$),
            ('WorkspaceAuditId', $expr$CASE WHEN (("Kind")::text = 'Transfer'::text) THEN "Id" ELSE NULL::uuid END$expr$)
        ) required(col, expression)
        EXCEPT
        SELECT a.attname::text, btrim(regexp_replace(pg_get_expr(d.adbin, d.adrelid), '[[:space:]]+', ' ', 'g'))
        FROM pg_attribute a JOIN pg_attrdef d ON d.adrelid = a.attrelid AND d.adnum = a.attnum
        WHERE a.attrelid = 'auth."WorkspaceOwnerOffers"'::regclass AND a.attgenerated = 's'
    ) OR NOT EXISTS (
        SELECT FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceOwnerOffers"'::regclass AND k.convalidated
          AND k.conname = 'CK_WorkspaceOwnerOffer_Transfer'
          AND pg_get_constraintdef(k.oid) =
              $expr$CHECK ((((("Kind")::text = 'Transfer'::text) AND ("NominatingMembershipId" IS NOT NULL) AND ("RecipientMembershipId" IS NOT NULL) AND ("NominatingMembershipId" <> "RecipientMembershipId")) OR ((("Kind")::text <> 'Transfer'::text) AND ("NominatingMembershipId" IS NULL) AND ("RecipientMembershipId" IS NULL) AND ("NominatorRevocationId" IS NULL))))$expr$
    ) THEN
        RAISE EXCEPTION 'Missing role deletion or owner offer safeguards. Check workspace migrations.';
    END IF;

    -- Support grants are a platform table read by the support policies. The lifetime, the end reasons tied to the
    -- closer and the deadline, one open grant per operator and the permanent audit receipt must hold in the schema,
    -- not only in the application.
    IF NOT EXISTS (
        SELECT FROM pg_class c
        WHERE c.oid = 'auth."WorkspaceSupportGrants"'::regclass AND c.relkind = 'r' AND c.relowner <> runtime
          AND NOT EXISTS (SELECT 1 FROM pg_inherits WHERE c.oid IN (inhparent, inhrelid))
          AND has_table_privilege(runtime, c.oid, 'SELECT')
          AND has_table_privilege(runtime, c.oid, 'INSERT')
          AND c.relowner = (SELECT relowner FROM pg_class WHERE oid = 'auth."Workspaces"'::regclass)
          AND c.relrowsecurity AND c.relforcerowsecurity AND row_security_active(c.oid)
          AND NOT EXISTS (SELECT 1 FROM aclexplode(c.relacl) a WHERE a.grantee = 0 OR
              (a.grantee = runtime AND (a.is_grantable OR a.privilege_type NOT IN ('SELECT', 'INSERT'))))
          AND NOT EXISTS (SELECT 1 FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) a
              WHERE attr.attrelid = c.oid AND (a.grantee = 0 OR
                  (a.grantee = runtime AND (a.is_grantable OR a.privilege_type <> 'UPDATE'))))
          AND ARRAY(SELECT attr.attname::text FROM pg_attribute attr
                    WHERE attr.attrelid = c.oid AND attr.attnum > 0 AND NOT attr.attisdropped
                      AND has_column_privilege(runtime, c.oid, attr.attnum, 'UPDATE')
                    ORDER BY attr.attname COLLATE "C") = ARRAY['EndReason', 'EndedAt', 'EndedByUserId']
    ) OR EXISTS (
        SELECT required.definition FROM (VALUES
            ('FOREIGN KEY ("Id") REFERENCES audit."AuditEvents"("Id") ON DELETE RESTRICT'),
            ('FOREIGN KEY ("TenantId") REFERENCES auth."Workspaces"("Id") ON DELETE RESTRICT'),
            ($expr$CHECK (("ExpiresAt" = ("StartedAt" + '00:15:00'::interval)))$expr$),
            ($expr$CHECK (((("EndedAt" IS NULL) AND ("EndReason" IS NULL) AND ("EndedByUserId" IS NULL)) OR (("EndedAt" IS NOT NULL) AND ("EndReason" IS NOT NULL) AND ("EndedAt" >= "StartedAt") AND (((("EndReason")::text = 'Expired'::text) AND ("EndedByUserId" IS NULL) AND ("EndedAt" >= "ExpiresAt")) OR ((("EndReason")::text = ANY ((ARRAY['Exited'::character varying, 'Revoked'::character varying])::text[])) AND ("EndedByUserId" IS NOT NULL) AND ("EndedAt" < "ExpiresAt"))))))$expr$)
        ) required(definition)
        EXCEPT
        SELECT pg_get_constraintdef(k.oid) FROM pg_constraint k
        WHERE k.conrelid = 'auth."WorkspaceSupportGrants"'::regclass AND k.convalidated
    ) OR NOT EXISTS (
        SELECT FROM pg_index i JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = i.indkey[0]
        WHERE i.indrelid = 'auth."WorkspaceSupportGrants"'::regclass AND a.attname = 'OperatorUserId'
          AND i.indisvalid AND i.indisunique AND i.indimmediate AND i.indnkeyatts = 1
          AND pg_get_expr(i.indpred, i.indrelid) = '("EndedAt" IS NULL)'
    ) THEN
        RAISE EXCEPTION 'Missing or unsafe support grant safeguards. Check workspace migrations.';
    END IF;

    -- Additional restrictive policies can hide existing owners from a recovery decision. Require the exact set.
    WITH tenant AS (
        SELECT name, format('(%I =%s%s)', CASE name WHEN 'Workspaces' THEN 'Id' ELSE 'TenantId' END,
            chr(10), tenant_key) AS predicate FROM unnest(tables) t(name)
    ), expected(rel, policy, cmd, using_expr, check_expr) AS (
        SELECT name, 'tenant_scope', '*', predicate, predicate FROM tenant WHERE name <> 'WorkspaceOwnerOffers'
        UNION ALL
        SELECT name, 'tenant_scope', '*',
            '(' || predicate || ' AND (' || nomination || ' OR ' || redemption || ' OR ' || transfer_read || '))',
            '(' || predicate || ' AND ' || nomination || ')'
        FROM tenant WHERE name = 'WorkspaceOwnerOffers'
        UNION ALL VALUES
            ('WorkspaceSupportGrants', 'support_read', 'r', 'true', NULL),
            ('WorkspaceSupportGrants', 'support_start', 'a', NULL,
                '(("EndedAt" IS NULL) AND ("StartedAt" >= transaction_timestamp()) AND ("StartedAt" <= statement_timestamp()))'),
            ('WorkspaceSupportGrants', 'support_end', 'w', '("EndedAt" IS NULL)',
                '(("EndedAt" IS NOT NULL) AND ("EndReason" IS NOT NULL) AND ("EndedAt" >= transaction_timestamp()) AND ("EndedAt" <= statement_timestamp()))'),
            ('Workspaces', 'platform_catalog', 'r', catalog_read, NULL),
            ('WorkspaceOwnerOffers', 'platform_catalog', 'r',
                left(catalog_read, -1) || ' AND (("Kind")::text <> ''Transfer''::text))', NULL),
            ('Workspaces', 'account_member', 'r', account_workspaces, NULL),
            ('WorkspaceOwnerOffers', 'account_read', 'r', member_read, NULL),
            ('WorkspaceMemberships', 'account_read', 'r', member_read, NULL),
            ('WorkspaceMemberships', 'account_lock', 'w', member_read, 'false'),
            ('WorkspaceMemberships', 'account_leave', 'd', '(' || member_read || ' AND (NOT "Owner"))', NULL),
            ('Workspaces', 'support_diagnostics', 'r',
                '(' || support_scope || $expr$ AND (("Status")::text <> 'Pending'::text) AND ("Id" = $expr$ || support_grant || '))', NULL),
            ('WorkspaceMemberships', 'support_diagnostics', 'r',
                '(' || support_scope || ' AND ("TenantId" = ' || support_grant || '))', NULL)
    ), installed AS (
        SELECT c.relname::text AS rel, p.polname::text AS policy, p.polcmd::text AS cmd,
            pg_get_expr(p.polqual, c.oid) AS using_expr, pg_get_expr(p.polwithcheck, c.oid) AS check_expr,
            p.polpermissive, p.polroles AS roles, obj_description(p.oid, 'pg_policy') AS marker
        FROM pg_class c JOIN pg_policy p ON p.polrelid = c.oid
        WHERE c.relnamespace = 'auth'::regnamespace AND c.relname = ANY (array_append(tables, 'WorkspaceSupportGrants'))
    )
    SELECT string_agg(rel || '.' || policy, ', ' ORDER BY rel, policy) INTO invalid
    FROM expected e FULL JOIN installed i USING (rel, policy)
    WHERE NOT i.polpermissive OR e.cmd IS DISTINCT FROM i.cmd OR e.using_expr IS DISTINCT FROM i.using_expr
       OR e.check_expr IS DISTINCT FROM i.check_expr OR i.roles IS DISTINCT FROM ARRAY[0::oid]
       OR i.marker IS DISTINCT FROM 'workspace-directory-row-security v1';
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Missing, unexpected or changed directory policies: %.', invalid;
    END IF;
    RAISE NOTICE 'Directory verification v1 passed.';
END
$verify$;

COMMIT;
