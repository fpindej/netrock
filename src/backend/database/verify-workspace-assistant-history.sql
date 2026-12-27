-- Verify workspace assistant history policy v2 as the actual runtime login, on a fresh connection after migrations.
-- Run with psql -X -v ON_ERROR_STOP=1 after verify-workspace-directory.sql, which checks the login itself.
-- Never use SET ROLE to simulate this login. No data reads, grants or repairs.
-- The retention purge also runs the statements between BEGIN READ ONLY and COMMIT inside its own transaction, read-only
-- in a savepoint it rolls back, under its table lock. Keep this shape: only SET LOCAL lines and the one DO $verify$
-- block between those two lines, or the purge refuses to run.
BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';

DO $verify$
DECLARE
    runtime oid := current_user::regrole;
    conversations oid := 'auth."WorkspaceConversations"'::regclass;
    exchanges oid := 'auth."WorkspaceExchanges"'::regclass;
    -- Exact pg_get_expr output with the fixed search path, shared with the directory contract. Do not normalize
    -- whitespace inside literals or trust policy names and comments alone. Review new PostgreSQL versions on upgrade.
    tenant_key text := $expr$CASE
    WHEN ((NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL)) THEN (NULLIF(current_setting('app.tenant_id'::text, true), ''::text))::uuid
    ELSE NULL::uuid
END$expr$;
    membership text := $expr$(("MembershipId")::text = NULLIF(current_setting('app.history_membership_id'::text, true), ''::text))$expr$;
    predicate text := '(("TenantId" =' || chr(10) || tenant_key || ') AND ' || membership || ')';
    -- Dormant conversations of every workspace, for the system purge alone. Exact pg_get_expr output, as above.
    purge text := $expr$("UpdatedAt" < (statement_timestamp() -
CASE
    WHEN ((NULLIF(current_setting('app.account_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.tenant_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.platform_directory'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.owner_offer'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.invitation_owner'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.invitation'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.history_membership_id'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.directory_transaction'::text, true), ''::text) IS NULL) AND (NULLIF(current_setting('app.support_grant'::text, true), ''::text) IS NULL) AND (current_setting('app.history_purge_days'::text, true) ~ '^([1-9]|[1-9][0-9]|[12][0-9][0-9]|3[0-5][0-9]|36[0-5])$'::text)) THEN ((((current_setting('app.history_purge_days'::text, true))::integer * 24))::double precision * '01:00:00'::interval)
    ELSE NULL::interval
END))$expr$;
    invalid text;
BEGIN
    IF current_user <> session_user OR current_setting('row_security') <> 'on'
       OR EXISTS (SELECT 1 FROM pg_roles WHERE oid = runtime AND (rolsuper OR rolbypassrls OR rolinherit))
       OR NOT has_schema_privilege(runtime, 'auth', 'USAGE') THEN
        RAISE EXCEPTION 'A direct, restricted workspace assistant history runtime login is required.'
            USING ERRCODE = 'insufficient_privilege';
    END IF;
    IF nullif(current_setting('app.history_membership_id', true), '') IS NOT NULL
       OR nullif(current_setting('app.history_purge_days', true), '') IS NOT NULL THEN
        RAISE EXCEPTION 'Workspace assistant history verification requires an unscoped connection.';
    END IF;

    -- Keep schema changes from racing the catalog checks. DML can continue.
    LOCK TABLE auth."WorkspaceConversations", auth."WorkspaceExchanges" IN ACCESS SHARE MODE;

    -- Conversations are created, renamed, advanced and deleted by their member, and deleted after retention by the
    -- purge. Exchanges are only appended and leave with their conversation through the cascade.
    WITH expected(oid, privileges) AS (
        VALUES (conversations, ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE']), (exchanges, ARRAY['SELECT', 'INSERT'])
    )
    SELECT string_agg(c.relname, ', ' ORDER BY c.relname) INTO invalid
    FROM expected e JOIN pg_class c ON c.oid = e.oid
    WHERE c.relkind <> 'r' OR c.relowner = runtime
       OR c.relowner <> (SELECT relowner FROM pg_class WHERE oid = 'auth."Workspaces"'::regclass)
       OR EXISTS (SELECT 1 FROM pg_inherits WHERE c.oid IN (inhparent, inhrelid))
       OR NOT (c.relrowsecurity AND c.relforcerowsecurity AND row_security_active(c.oid))
       OR EXISTS (SELECT 1 FROM unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']) p(priv)
                  WHERE has_table_privilege(runtime, c.oid, p.priv) <> (p.priv = ANY (e.privileges)))
       OR EXISTS (SELECT 1 FROM aclexplode(c.relacl) a WHERE a.grantee = 0 OR
           (a.grantee = runtime AND (a.is_grantable OR NOT a.privilege_type = ANY (e.privileges))))
       OR EXISTS (SELECT 1 FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) column_grant
                  WHERE attr.attrelid = c.oid AND column_grant.grantee IN (0, runtime))
       OR has_any_column_privilege(runtime, c.oid, 'REFERENCES');
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Unsafe workspace assistant history ownership, grants or row security on %.', invalid;
    END IF;

    -- A conversation belongs to one membership of its workspace and leaves with it, an exchange belongs to a
    -- conversation of the same workspace and membership and leaves with it, a slot is unique per membership, and no
    -- key holds the empty GUID.
    WITH expected(oid, definition) AS (
        VALUES
            (conversations, 'PRIMARY KEY ("TenantId", "Id")'),
            (conversations, 'UNIQUE ("TenantId", "MembershipId", "Id")'),
            (conversations, 'FOREIGN KEY ("TenantId", "MembershipId") REFERENCES auth."WorkspaceMemberships"("TenantId", "Id") ON DELETE CASCADE'),
            (conversations, $def$CHECK ((("TenantId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("Id" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("MembershipId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("Revision" <> '00000000-0000-0000-0000-000000000000'::uuid)))$def$),
            (exchanges, 'PRIMARY KEY ("TenantId", "ConversationId", "Sequence")'),
            (exchanges, 'FOREIGN KEY ("TenantId", "MembershipId", "ConversationId") REFERENCES auth."WorkspaceConversations"("TenantId", "MembershipId", "Id") ON DELETE CASCADE'),
            (exchanges, $def$CHECK ((("TenantId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("MembershipId" <> '00000000-0000-0000-0000-000000000000'::uuid) AND ("ConversationId" <> '00000000-0000-0000-0000-000000000000'::uuid)))$def$)
    )
    SELECT string_agg(e.definition, '; ') INTO invalid
    FROM expected e
    WHERE NOT EXISTS (
        SELECT FROM pg_constraint k
        WHERE k.conrelid = e.oid AND k.convalidated AND NOT k.condeferrable AND pg_get_constraintdef(k.oid) = e.definition);
    IF invalid IS NULL AND NOT EXISTS (
        SELECT FROM pg_index i
        WHERE i.indrelid = conversations AND i.indisvalid AND i.indisunique AND i.indimmediate AND i.indpred IS NULL
          AND i.indexprs IS NULL AND i.indnkeyatts = 3
          AND (SELECT array_agg(a.attname::text ORDER BY k.ord) FROM unnest(i.indkey) WITH ORDINALITY k(attnum, ord)
               JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = k.attnum)
              = ARRAY['TenantId', 'MembershipId', 'Slot']
    ) THEN
        invalid := 'unique ("TenantId", "MembershipId", "Slot")';
    END IF;
    -- The retention purge scans "UpdatedAt" across every workspace.
    IF invalid IS NULL AND NOT EXISTS (
        SELECT FROM pg_index i JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_am am ON am.oid = ic.relam
        WHERE i.indrelid = conversations AND i.indisvalid AND i.indisready AND i.indpred IS NULL
          AND i.indexprs IS NULL AND i.indnkeyatts = 1 AND am.amname = 'btree'
          AND (SELECT a.attname::text FROM pg_attribute a WHERE a.attrelid = i.indrelid AND a.attnum = i.indkey[0])
              = 'UpdatedAt'
    ) THEN
        invalid := 'index ("UpdatedAt")';
    END IF;
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Missing workspace assistant history safeguards: %. Check workspace migrations.', invalid;
    END IF;

    -- Every policy, restrictive ones included, must be exactly the managed set: a restrictive policy could hide an
    -- occupied slot from the slot allocation or a conversation from its own member.
    WITH expected(oid, policy, cmd, using_expr, check_expr) AS (
        VALUES (conversations, 'history_read', 'r', predicate, NULL),
               (conversations, 'history_insert', 'a', NULL, predicate),
               (conversations, 'history_update', 'w', predicate, predicate),
               (conversations, 'history_delete', 'd', predicate, NULL),
               (conversations, 'history_purge', 'd', purge, NULL),
               (exchanges, 'history_read', 'r', predicate, NULL),
               (exchanges, 'history_insert', 'a', NULL, predicate)
    ), installed AS (
        SELECT p.polrelid AS oid, p.polname::text AS policy, p.polcmd::text AS cmd, p.polpermissive,
            pg_get_expr(p.polqual, p.polrelid) AS using_expr, pg_get_expr(p.polwithcheck, p.polrelid) AS check_expr,
            p.polroles AS roles, obj_description(p.oid, 'pg_policy') AS marker
        FROM pg_policy p
        WHERE p.polrelid IN (conversations, exchanges)
    )
    SELECT string_agg(format('%s on %s', policy, oid::regclass), ', ' ORDER BY oid, policy) INTO invalid
    FROM expected e FULL JOIN installed i USING (oid, policy)
    WHERE NOT i.polpermissive OR e.cmd IS DISTINCT FROM i.cmd OR e.using_expr IS DISTINCT FROM i.using_expr
       OR e.check_expr IS DISTINCT FROM i.check_expr OR i.roles IS DISTINCT FROM ARRAY[0::oid]
       OR i.marker IS DISTINCT FROM 'workspace-assistant-history-row-security v2';
    IF invalid IS NOT NULL THEN
        RAISE EXCEPTION 'Missing, unexpected or changed workspace assistant history policies: %.', invalid;
    END IF;
    RAISE NOTICE 'Workspace assistant history verification v2 passed.';
END
$verify$;

COMMIT;
