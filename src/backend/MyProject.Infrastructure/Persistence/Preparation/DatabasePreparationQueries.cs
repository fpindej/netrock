namespace MyProject.Infrastructure.Persistence.Preparation;

/// <summary>
/// Catalog queries for the owner process. Resolve catalog names with
/// <c>search_path = pg_catalog, pg_temp</c> so no object outside the catalog can shadow a name.
/// </summary>
internal static class DatabasePreparationQueries
{
    /// <summary>The schema the Hangfire installer and the production storage use.</summary>
    internal const string HangfireSchema = "hangfire";

    /// <summary>
    /// The runtime uses mapped tables and the pinned job store when installed. Job storage survives
    /// disabling scheduling. Schema histories and installation mode are read-only. Both audit logs are append-only.
    /// </summary>
    private const string AllowedObjects = $"""
        WITH
        mapped AS (
            SELECT c.oid FROM unnest(@schemas::text[], @tables::text[]) m(nsp, rel)
            JOIN pg_namespace n ON n.nspname = m.nsp
            JOIN pg_class c ON c.relnamespace = n.oid AND c.relname = m.rel AND c.relkind IN ('r', 'p')),
        read_only_tables AS (
            SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind = 'r' AND ((n.nspname = 'public' AND c.relname = '__EFMigrationsHistory')
                OR (n.nspname = 'auth' AND c.relname = 'WorkspaceInstallation' AND c.oid IN (SELECT oid FROM mapped))
                OR (n.nspname = '{HangfireSchema}' AND c.relname = 'schema'))),
        allowed_tables AS (
            SELECT oid FROM mapped WHERE oid NOT IN (SELECT oid FROM read_only_tables)
            UNION
            SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = '{HangfireSchema}' AND c.relkind = 'r'
              AND c.relname = ANY (@jobs::text[])),
        append_only AS (
            SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE ((n.nspname = 'audit' AND c.relname IN ('AuditEvents', 'WorkspaceAuditEvents'))
                   OR (n.nspname = 'auth' AND c.relname IN ('WorkspaceExchanges', 'WorkspaceSupportGrants')))
              AND c.oid IN (SELECT oid FROM mapped)),
        no_delete AS (
            SELECT c.oid FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'auth' AND c.relname IN ('AssistantWorkspaceUsage', 'AssistantWorkspacePolicies', 'AssistantWorkspaceKeys', 'AssistantFundingUsage') AND c.oid IN (SELECT oid FROM mapped)),
        allowed_sequences AS (
            SELECT DISTINCT d.objid AS oid FROM pg_depend d
            JOIN pg_class s ON s.oid = d.objid AND s.relkind = 'S'
            WHERE d.classid = 'pg_class'::regclass AND d.refclassid = 'pg_class'::regclass
              AND d.deptype IN ('a', 'i') AND d.refobjid IN (SELECT oid FROM allowed_tables)),
        allowed_schemas AS (
            SELECT DISTINCT c.relnamespace AS oid FROM pg_class c WHERE c.oid IN (SELECT oid FROM allowed_tables))
        """;

    /// <summary>Quoted targets grouped by namespace, writable, append-only, read-only and sequence grants.</summary>
    internal const string GrantTargets = AllowedObjects + """

        SELECT 'n', format('%I', n.nspname) FROM pg_namespace n WHERE n.oid IN (SELECT oid FROM allowed_schemas)
        UNION ALL
        SELECT 't', format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid IN (SELECT oid FROM allowed_tables) AND c.oid NOT IN (SELECT oid FROM append_only UNION SELECT oid FROM no_delete)
        UNION ALL
        SELECT 'c', format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid IN (SELECT oid FROM no_delete)
        UNION ALL
        SELECT 'a', format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid IN (SELECT oid FROM append_only)
        UNION ALL
        SELECT 'e', format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid IN (SELECT oid FROM append_only) AND n.nspname = 'auth' AND c.relname = 'WorkspaceSupportGrants'
        UNION ALL
        SELECT 'r', format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid IN (SELECT oid FROM read_only_tables)
        UNION ALL
        SELECT 's', format('%I.%I', n.nspname, c.relname) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE c.oid IN (SELECT oid FROM allowed_sequences)
        ORDER BY 1, 2
        """;

    /// <summary>
    /// Every violation of the role separation, one message per row in a stable order. With <c>@complete</c> false
    /// (before installing) only forbidden state is reported; with it true (after granting) the grants must also be
    /// complete and every mapped table present.
    /// </summary>
    /// <remarks>Effective privileges include PUBLIC. No role other than the owner and the runtime role may hold an
    /// ACL entry on a mapped or job table or its sequences, and the owner's default privileges must not grant future
    /// tables or sequences in the application schemas to anyone. The default public schema belongs to
    /// pg_database_owner. The owner role must be dedicated to preparation. Only development may use the
    /// local PostgreSQL administrator, which is exempt from both owner checks.</remarks>
    internal const string Problems = AllowedObjects + $"""
        ,
        owner AS (
            SELECT r.*, current_user <> session_user AS switched FROM pg_roles r WHERE r.rolname = current_user),
        runtime AS (SELECT r.* FROM pg_roles r WHERE r.rolname = @runtime),
        user_namespaces AS (
            SELECT n.oid, n.nspname, n.nspowner FROM pg_namespace n
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname !~ '^pg_(toast|temp_)'),
        relations AS (
            SELECT c.oid, c.relkind, c.relowner, format('%I.%I', n.nspname, c.relname) AS name,
                   c.oid IN (SELECT oid FROM allowed_tables) AS table_allowed,
                   c.oid IN (SELECT oid FROM append_only) AS append_only,
                   c.oid IN (SELECT oid FROM no_delete) AS no_delete,
                   c.oid IN (SELECT oid FROM read_only_tables) AS read_only,
                   c.oid IN (SELECT oid FROM allowed_sequences) AS sequence_allowed,
                   -- Permit only an extension's original public read grant. Never exempt application
                   -- tables, user-created views, column grants, or direct grants to the runtime login.
                   c.oid NOT IN (SELECT oid FROM allowed_tables UNION SELECT oid FROM read_only_tables)
                     AND c.relkind IN ('r', 'v') AND EXISTS (
                         SELECT FROM pg_init_privs i CROSS JOIN LATERAL aclexplode(i.initprivs) a
                         WHERE i.classoid = 'pg_class'::regclass AND i.objoid = c.oid AND i.objsubid = 0
                           AND i.privtype = 'e' AND a.grantee = 0 AND a.privilege_type = 'SELECT'
                           AND i.initprivs = c.relacl) AS extension_read
            FROM pg_class c JOIN user_namespaces n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f', 'S')),
        table_privileges AS (
            SELECT p.priv FROM unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER']
                || CASE WHEN current_setting('server_version_num')::int >= 170000 THEN ARRAY['MAINTAIN'] ELSE ARRAY[]::text[] END) p(priv)),
        problems AS (
            SELECT 1 AS rank, 'The owner connection must log in as the owner role itself, without SET ROLE.' AS problem
            FROM owner WHERE switched
            UNION ALL
            SELECT 2, 'The owner role must not be a superuser.' FROM owner WHERE rolsuper AND NOT (@development AND current_user = 'postgres')
            UNION ALL
            SELECT 2, 'The owner role must not have CREATEDB, CREATEROLE, REPLICATION or BYPASSRLS.'
            FROM owner WHERE (rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls)
              AND NOT (@development AND current_user = 'postgres')
            UNION ALL
            -- The owner must have no access through other roles.
            SELECT 2, format('The owner role must not be a member of %I.', pg_get_userbyid(m.roleid))
            FROM owner JOIN pg_auth_members m ON m.member = owner.oid WHERE NOT (@development AND current_user = 'postgres')
            UNION ALL
            SELECT 2, format('Role %I must not be a member of the owner role.', pg_get_userbyid(m.member))
            FROM owner JOIN pg_auth_members m ON m.roleid = owner.oid JOIN pg_roles creator ON creator.oid = m.member
            WHERE NOT (@development AND current_user = 'postgres')
              -- A managed cluster may retain the bootstrap grant to its trusted role administrator.
              -- This is still administrative control. Never permit inherited access or SET ROLE.
              AND NOT (m.grantor = 10 AND creator.rolcreaterole AND m.admin_option AND NOT m.inherit_option AND NOT m.set_option
                       AND (SELECT count(*) FROM pg_auth_members WHERE roleid = owner.oid) = 1)
            UNION ALL
            SELECT 3, 'The runtime role does not exist.' WHERE NOT EXISTS (SELECT 1 FROM runtime)
            UNION ALL
            SELECT 4, 'The runtime role must differ from the owner role.' FROM runtime, owner WHERE runtime.oid = owner.oid
            UNION ALL
            SELECT 5, 'The runtime role must be a login that is valid now.' FROM runtime
            WHERE NOT rolcanlogin OR rolconnlimit = 0 OR coalesce(rolvaliduntil <= now(), false)
            UNION ALL
            SELECT 6, 'The runtime role must not be a superuser or hold CREATEDB, CREATEROLE, REPLICATION, BYPASSRLS or INHERIT.'
            FROM runtime WHERE rolsuper OR rolcreatedb OR rolcreaterole OR rolreplication OR rolbypassrls OR rolinherit
            UNION ALL
            SELECT 7, format('The runtime role must not be a member of %I.', pg_get_userbyid(m.roleid))
            FROM runtime JOIN pg_auth_members m ON m.member = runtime.oid
            UNION ALL
            SELECT 8, 'The runtime role must not own objects in this database.' FROM runtime
            WHERE EXISTS (SELECT 1 FROM pg_database d WHERE d.datname = current_database() AND d.datdba = runtime.oid)
               OR EXISTS (SELECT 1 FROM pg_shdepend s WHERE s.refclassid = 'pg_authid'::regclass AND s.refobjid = runtime.oid
                          AND s.deptype = 'o' AND s.dbid = (SELECT oid FROM pg_database WHERE datname = current_database()))
            UNION ALL
            SELECT 9, 'The runtime role must not create objects in the database.' FROM runtime
            WHERE has_database_privilege(runtime.oid, current_database(), 'CREATE')
            UNION ALL
            SELECT 10, format('The runtime role must not create objects in schema %I.', n.nspname)
            FROM runtime, user_namespaces n WHERE has_schema_privilege(runtime.oid, n.oid, 'CREATE')
            UNION ALL
            SELECT 11, 'Default privileges must not grant future tables, sequences or schemas to the runtime role or PUBLIC.'
            FROM runtime WHERE EXISTS (
                SELECT 1 FROM pg_default_acl d, aclexplode(d.defaclacl) a
                WHERE d.defaclobjtype IN ('r', 'S', 'n') AND a.grantee IN (runtime.oid, 0))
            UNION ALL
            -- Tables and sequences the owner creates while migrating must start with no third-party grant.
            -- Default privileges in unrelated schemas and those of other roles never apply to them.
            SELECT DISTINCT 11, format('Default privileges of the owner role must not grant future %s in %s to %I.',
                CASE d.defaclobjtype WHEN 'r' THEN 'tables' ELSE 'sequences' END,
                CASE WHEN d.defaclnamespace = 0 THEN 'every schema' ELSE format('schema %I', n.nspname) END,
                pg_get_userbyid(a.grantee))
            FROM owner, pg_default_acl d LEFT JOIN pg_namespace n ON n.oid = d.defaclnamespace,
                 aclexplode(d.defaclacl) a
            WHERE d.defaclrole = owner.oid AND d.defaclobjtype IN ('r', 'S')
              AND (d.defaclnamespace = 0 OR n.nspname = 'public' OR n.nspname = ANY (@schemas::text[])
                   OR (@hangfire AND n.nspname = '{HangfireSchema}'))
              AND a.grantee NOT IN (0, owner.oid) AND a.grantee IS DISTINCT FROM (SELECT oid FROM runtime)
            UNION ALL
            SELECT 12, format('The runtime role must not hold %s on %s.', p.priv, r.name)
            FROM runtime, relations r, table_privileges p
            WHERE r.relkind <> 'S' AND has_table_privilege(runtime.oid, r.oid, p.priv)
              AND NOT ((r.read_only OR r.extension_read) AND p.priv = 'SELECT')
              AND NOT (r.append_only AND p.priv IN ('SELECT', 'INSERT'))
              AND NOT (r.no_delete AND p.priv IN ('SELECT', 'INSERT', 'UPDATE'))
              AND NOT (r.table_allowed AND NOT r.append_only AND NOT r.no_delete AND p.priv IN ('SELECT', 'INSERT', 'UPDATE', 'DELETE'))
            UNION ALL
            SELECT 13, format('The runtime role must not hold column %s on %s.', p.priv, r.name)
            FROM runtime, relations r, unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'REFERENCES']) p(priv)
            WHERE r.relkind <> 'S' AND has_any_column_privilege(runtime.oid, r.oid, p.priv)
              AND NOT has_table_privilege(runtime.oid, r.oid, p.priv)
              AND NOT (r.append_only AND r.name = 'auth."WorkspaceSupportGrants"' AND p.priv = 'UPDATE'
                  AND NOT EXISTS (SELECT 1 FROM pg_attribute attr
                      WHERE attr.attrelid = r.oid AND attr.attnum > 0 AND NOT attr.attisdropped
                        AND attr.attname NOT IN ('EndedAt', 'EndedByUserId', 'EndReason')
                        AND has_column_privilege(runtime.oid, r.oid, attr.attnum, 'UPDATE')))
            UNION ALL
            SELECT 14, format('The runtime role must not hold %s on sequence %s.', p.priv, r.name)
            FROM runtime, relations r, unnest(ARRAY['USAGE', 'SELECT', 'UPDATE']) p(priv)
            WHERE r.relkind = 'S' AND has_sequence_privilege(runtime.oid, r.oid, p.priv)
              AND NOT (r.sequence_allowed AND p.priv IN ('USAGE', 'SELECT'))
            UNION ALL
            SELECT 14, format('PUBLIC or transferable privileges on %s are forbidden.', r.name)
            FROM runtime, relations r JOIN pg_class c ON c.oid = r.oid
            WHERE EXISTS (SELECT FROM aclexplode(c.relacl) a
                WHERE (a.grantee = 0 AND NOT (r.extension_read AND a.privilege_type = 'SELECT' AND NOT a.is_grantable))
                   OR (a.grantee = runtime.oid AND a.is_grantable))
               OR EXISTS (SELECT FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) a
                WHERE attr.attrelid = c.oid AND (a.grantee = 0 OR (a.grantee = runtime.oid AND a.is_grantable)))
            UNION ALL
            -- Session settings, not roles, scope the row policies, so no other role may hold any privilege on
            -- protected objects. Superusers and predefined data roles bypass these ACLs and are not checked here.
            SELECT DISTINCT 14, format('Role %I must not hold %s%s on %s%s.', pg_get_userbyid(a.grantee),
                CASE WHEN a.column_grant THEN 'column ' ELSE '' END, a.privilege_type,
                CASE WHEN r.relkind = 'S' THEN 'sequence ' ELSE '' END, r.name)
            FROM owner, relations r JOIN pg_class c ON c.oid = r.oid CROSS JOIN LATERAL (
                SELECT x.grantee, x.privilege_type, false AS column_grant FROM aclexplode(c.relacl) x
                UNION ALL
                SELECT x.grantee, x.privilege_type, true FROM pg_attribute attr CROSS JOIN LATERAL aclexplode(attr.attacl) x
                WHERE attr.attrelid = c.oid AND attr.attnum > 0 AND NOT attr.attisdropped) a
            WHERE (r.table_allowed OR r.read_only OR r.sequence_allowed)
              AND a.grantee NOT IN (0, owner.oid, c.relowner) AND a.grantee IS DISTINCT FROM (SELECT oid FROM runtime)
            UNION ALL
            SELECT 15, format('%s must be owned by the owner role.', r.name)
            FROM owner, relations r WHERE (r.table_allowed OR r.sequence_allowed OR r.read_only) AND r.relowner <> owner.oid
            UNION ALL
            SELECT 16, format('Schema %I must be owned by the owner role.', n.nspname)
            FROM owner, user_namespaces n
            WHERE (n.oid IN (SELECT oid FROM allowed_schemas) OR n.nspname = ANY (@schemas::text[])
                   OR (@hangfire AND n.nspname = '{HangfireSchema}'))
              AND n.nspowner <> owner.oid
              AND NOT (n.nspowner = 'pg_database_owner'::regrole
                       AND EXISTS (SELECT 1 FROM pg_database d WHERE d.datname = current_database() AND d.datdba = owner.oid))
            UNION ALL
            SELECT 17, format('Mapped table %I.%I is missing.', m.nsp, m.rel)
            FROM unnest(@schemas::text[], @tables::text[]) m(nsp, rel)
            WHERE @complete AND NOT EXISTS (
                SELECT 1 FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = m.nsp AND c.relname = m.rel AND c.oid IN (SELECT oid FROM mapped))
            UNION ALL
            SELECT 18, format('Hangfire table %I.%I is missing.', '{HangfireSchema}', j.name)
            FROM unnest(@jobs::text[]) j(name)
            WHERE @complete AND @hangfire AND NOT EXISTS (
                SELECT FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = '{HangfireSchema}' AND c.relname = j.name AND c.oid IN (SELECT oid FROM allowed_tables))
            UNION ALL
            SELECT 19, format('The runtime role lacks %s on %s.', p.priv, r.name)
            FROM runtime, relations r, unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE']) p(priv)
            WHERE @complete AND r.table_allowed AND (NOT r.append_only OR p.priv IN ('SELECT', 'INSERT'))
              AND (NOT r.no_delete OR p.priv <> 'DELETE')
              AND NOT has_table_privilege(runtime.oid, r.oid, p.priv)
            UNION ALL
            SELECT 20, format('The runtime role lacks %s on sequence %s.', p.priv, r.name)
            FROM runtime, relations r, unnest(ARRAY['USAGE', 'SELECT']) p(priv)
            WHERE @complete AND r.sequence_allowed AND NOT has_sequence_privilege(runtime.oid, r.oid, p.priv)
            UNION ALL
            SELECT 21, format('The runtime role lacks SELECT on %s.', r.name)
            FROM runtime, relations r WHERE @complete AND r.read_only AND NOT has_table_privilege(runtime.oid, r.oid, 'SELECT')
            UNION ALL
            SELECT 23, 'The runtime role requires CONNECT on this database.' FROM runtime
            WHERE NOT has_database_privilege(runtime.oid, current_database(), 'CONNECT')
            UNION ALL
            SELECT 22, format('The runtime role lacks USAGE on schema %I.', n.nspname)
            FROM runtime, user_namespaces n
            WHERE @complete AND n.oid IN (SELECT oid FROM allowed_schemas) AND NOT has_schema_privilege(runtime.oid, n.oid, 'USAGE'))
        SELECT problem FROM problems ORDER BY rank, problem COLLATE "C"
        """;
}
