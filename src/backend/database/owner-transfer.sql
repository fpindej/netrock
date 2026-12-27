-- Owner transfer, version 1.
--
-- Moves an initialized application database from the previous owner (by default the postgres superuser, as in
-- v2.6.3 and earlier) to a separate, already provisioned non-superuser owner, so that the owner process run with
-- --prepare-database can migrate it. Run it once, offline, as a superuser connected directly (no pooler) to the
-- primary and to the application database itself. Dry run by default; apply=on commits:
--
--     psql -X -q -v ON_ERROR_STOP=1 -v database=<db> -v owner=<owner role> -v runtime=<runtime role> \
--         -f owner-transfer.sql                                                              (dry run)
--     ... -v apply=on -f owner-transfer.sql                                                   (apply)
--
-- Optional: previous_owner (default postgres); schemas, the comma-separated application schemas (default
-- auth,audit,hangfire, never public); tables, comma-separated qualified tables outside those schemas, such as
-- public."Orders" in a derived project. The template's public tables are always included when present:
-- "__EFMigrationsHistory" and the six "Assistant*" tables.
--
-- Scope: the current database, the listed schemas that exist and every table, view, materialized view and
-- standalone sequence in them, and the listed tables. Indexes, owned sequences, constraints, triggers and policies
-- follow their table. Only objects owned by previous_owner change. It never creates, alters or grants roles, never
-- uses REASSIGN OWNED, never changes another database, the public schema or anything outside the scope, and never
-- grants data access (--prepare-database grants the runtime role afterwards).
--
-- Everything runs in one transaction that rolls back unless every check passes and apply is on. The checks: apply
-- is on or off; database names the current database; this is a primary; the session is a superuser without SET
-- ROLE; owner and runtime are distinct existing logins, neither a superuser, owner not a member of previous_owner;
-- no other client is connected; the database and every scoped object belong to previous_owner or owner; the scoped
-- schemas hold no function, type, operator, extension or other object kind this file does not move. After the
-- changes, nothing in scope may still belong to previous_owner. The output lists each change and the statements that
-- undo it. Running it again after a successful apply reports no changes.

\set ON_ERROR_STOP on
\if :{?apply}
\else
\set apply off
\endif
\if :{?database}
\else
\set database ''
\endif
\if :{?owner}
\else
\set owner ''
\endif
\if :{?runtime}
\else
\set runtime ''
\endif
\if :{?previous_owner}
\else
\set previous_owner postgres
\endif
\if :{?schemas}
\else
\set schemas auth,audit,hangfire
\endif
\if :{?tables}
\else
\set tables ''
\endif
BEGIN;
SET LOCAL owner_transfer.apply = :'apply';
SET LOCAL owner_transfer.database = :'database';
SET LOCAL owner_transfer.owner = :'owner';
SET LOCAL owner_transfer.runtime = :'runtime';
SET LOCAL owner_transfer.previous_owner = :'previous_owner';
SET LOCAL owner_transfer.schemas = :'schemas';
SET LOCAL owner_transfer.tables = :'tables';
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';

CREATE TEMP TABLE owner_transfer_plan (step int GENERATED ALWAYS AS IDENTITY, kind text NOT NULL, object text NOT NULL,
    change text NOT NULL, undo text NOT NULL) ON COMMIT DROP;

DO $$
DECLARE
    owner_name CONSTANT text := current_setting('owner_transfer.owner');
    runtime_name CONSTANT text := current_setting('owner_transfer.runtime');
    previous_name CONSTANT text := current_setting('owner_transfer.previous_owner');
    owner_role pg_roles;
    runtime_role pg_roles;
    previous_oid oid;
    database_owner oid;
    schema_names text[];
    schema_oids oid[];
    table_oids oid[] := ARRAY[]::oid[];
    item text;
    parts text[];
    target oid;
    problems text[] := ARRAY[]::text[];
    others int;
    r record;
BEGIN
    IF current_setting('owner_transfer.apply') NOT IN ('on', 'off') THEN
        RAISE EXCEPTION 'owner transfer: apply must be on or off.' USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF current_setting('owner_transfer.database') IS DISTINCT FROM current_database() THEN
        RAISE EXCEPTION 'owner transfer: set database to the name of the database this session is connected to.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    IF pg_is_in_recovery() THEN
        RAISE EXCEPTION 'owner transfer: connect directly to the primary, not a standby.' USING ERRCODE = 'read_only_sql_transaction';
    END IF;
    IF session_user <> current_user OR NOT (SELECT rolsuper FROM pg_roles WHERE rolname = current_user) THEN
        RAISE EXCEPTION 'owner transfer: run as a superuser login, without SET ROLE.' USING ERRCODE = 'insufficient_privilege';
    END IF;

    SELECT * INTO owner_role FROM pg_roles WHERE rolname = owner_name;
    SELECT * INTO runtime_role FROM pg_roles WHERE rolname = runtime_name;
    SELECT oid INTO previous_oid FROM pg_roles WHERE rolname = previous_name;
    IF owner_role.oid IS NULL THEN
        problems := problems || 'the owner role does not exist; provision it first'::text;
    ELSIF owner_role.rolsuper OR NOT owner_role.rolcanlogin THEN
        problems := problems || 'the owner role must be a login and not a superuser'::text;
    END IF;
    IF runtime_role.oid IS NULL THEN
        problems := problems || 'the runtime role does not exist; provision it first'::text;
    ELSIF runtime_role.rolsuper OR NOT runtime_role.rolcanlogin THEN
        problems := problems || 'the runtime role must be a login and not a superuser'::text;
    END IF;
    IF previous_oid IS NULL THEN
        problems := problems || 'the previous owner role does not exist'::text;
    END IF;
    IF owner_role.oid = runtime_role.oid OR owner_role.oid = previous_oid OR runtime_role.oid = previous_oid THEN
        problems := problems || 'owner, runtime and previous owner must be three different roles'::text;
    ELSIF owner_role.oid IS NOT NULL AND previous_oid IS NOT NULL AND pg_has_role(owner_role.oid, previous_oid, 'MEMBER') THEN
        problems := problems || 'the owner role must not be a member of the previous owner'::text;
    END IF;
    IF owner_role.rolbypassrls OR owner_role.rolcreaterole OR owner_role.rolcreatedb OR owner_role.rolreplication
       OR owner_role.rolconnlimit = 0 OR pg_has_role(owner_role.oid, runtime_role.oid, 'MEMBER') THEN
        problems := problems || 'provision a dedicated, unprivileged owner login'::text;
    END IF;
    IF runtime_role.rolinherit OR runtime_role.rolbypassrls OR runtime_role.rolcreaterole OR runtime_role.rolcreatedb
       OR runtime_role.rolreplication OR runtime_role.rolconnlimit = 0
       OR EXISTS (SELECT FROM pg_auth_members WHERE member = runtime_role.oid) THEN
        problems := problems || 'runtime must be a restricted NOINHERIT login without memberships'::text;
    END IF;
    IF array_length(problems, 1) > 0 THEN
        RAISE EXCEPTION 'owner transfer: %.', array_to_string(problems, '; ') USING ERRCODE = 'invalid_parameter_value';
    END IF;

    IF to_regclass('auth."Users"') IS NULL OR to_regclass('public."__EFMigrationsHistory"') IS NULL THEN
        RAISE EXCEPTION 'owner transfer: expected the application accounts and migration history in this database.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    -- Fail closed even when a session's client type is hidden.
    SELECT count(*) INTO others FROM pg_stat_activity
    WHERE datname = current_database() AND pid <> pg_backend_pid()
      AND leader_pid IS DISTINCT FROM pg_backend_pid()
      AND (backend_type IS NULL OR backend_type = 'client backend');
    IF others > 0 THEN
        RAISE EXCEPTION 'owner transfer: % other client connection(s) to this database; stop every application instance first.',
            others USING ERRCODE = 'object_in_use';
    END IF;

    -- Scope: listed schemas (never public or a system schema) and listed tables, all named exactly.
    schema_names := array_remove(string_to_array(current_setting('owner_transfer.schemas'), ','), '');
    FOREACH item IN ARRAY coalesce(schema_names, ARRAY[]::text[]) LOOP
        IF item !~ '^[a-z_][a-z0-9_]{0,62}$' OR item IN ('public', 'information_schema') OR item ~ '^pg_' THEN
            RAISE EXCEPTION 'owner transfer: schemas must list lowercase application schemas, never public or a system schema.'
                USING ERRCODE = 'invalid_parameter_value';
        END IF;
    END LOOP;
    SELECT coalesce(array_agg(oid), ARRAY[]::oid[]) INTO schema_oids FROM pg_namespace WHERE nspname = ANY (schema_names);

    -- The template's own public tables are included when present; listed tables must exist.
    FOREACH item IN ARRAY array_remove(string_to_array(current_setting('owner_transfer.tables'), ','), '')
        || ARRAY['?public."__EFMigrationsHistory"', '?public."AssistantActionApprovals"', '?public."AssistantConversations"',
                 '?public."AssistantExchanges"', '?public."AssistantPersonalKeys"', '?public."AssistantSettings"',
                 '?public."AssistantUsage"'] LOOP
        BEGIN
            parts := parse_ident(btrim(ltrim(item, '?')));
        EXCEPTION WHEN invalid_parameter_value THEN
            parts := NULL;
        END;
        IF array_length(parts, 1) IS DISTINCT FROM 2 THEN
            RAISE EXCEPTION 'owner transfer: tables must list schema-qualified names.' USING ERRCODE = 'invalid_parameter_value';
        END IF;
        SELECT c.oid INTO target FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
        WHERE n.nspname = parts[1] AND c.relname = parts[2] AND c.relkind IN ('r', 'p')
          AND n.nspname <> 'information_schema' AND n.nspname !~ '^pg_';
        IF target IS NULL AND item LIKE '?%' THEN
            CONTINUE;
        ELSIF target IS NULL THEN
            RAISE EXCEPTION 'owner transfer: table %.% does not exist.', quote_ident(parts[1]), quote_ident(parts[2])
                USING ERRCODE = 'undefined_table';
        END IF;
        table_oids := table_oids || target;
    END LOOP;

    -- Relations in scope. Owned sequences (serial and identity) and indexes move with their table.
    CREATE TEMP TABLE owner_transfer_scope ON COMMIT DROP AS
    SELECT c.oid, c.relkind, c.relowner, format('%I.%I', n.nspname, c.relname) AS name
    FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
    WHERE (c.relnamespace = ANY (schema_oids) OR c.oid = ANY (table_oids))
      AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f', 'c')
      AND NOT EXISTS (SELECT FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid
                      AND (d.deptype = 'e' OR (c.relkind = 'S' AND d.refclassid = 'pg_class'::regclass AND d.deptype IN ('a', 'i'))));

    problems := ARRAY[]::text[];
    SELECT datdba INTO database_owner FROM pg_database WHERE datname = current_database();
    IF database_owner NOT IN (previous_oid, owner_role.oid) THEN
        problems := problems || format('database %I belongs to %I', current_database(), pg_get_userbyid(database_owner));
    END IF;
    FOR r IN
        SELECT format('schema %I belongs to %I', nspname, pg_get_userbyid(nspowner)) AS problem FROM pg_namespace
        WHERE oid = ANY (schema_oids) AND nspowner NOT IN (previous_oid, owner_role.oid)
        UNION ALL
        SELECT format('%s belongs to %I', name, pg_get_userbyid(relowner)) FROM owner_transfer_scope
        WHERE relowner NOT IN (previous_oid, owner_role.oid)
        UNION ALL
        SELECT format('%s is a %s, which this file does not move', name,
                      CASE relkind WHEN 'f' THEN 'foreign table' ELSE 'composite type' END)
        FROM owner_transfer_scope WHERE relkind IN ('f', 'c') AND relowner <> owner_role.oid
        UNION ALL
        -- Other object kinds in the scoped schemas, unless they belong to an extension or already to the owner.
        SELECT format('%s %s is not moved by this file', o.kind, o.name) FROM (
            SELECT 'function'::text AS kind, p.oid::regprocedure::text AS name, p.proowner AS owner, 'pg_proc'::regclass AS cls, p.oid
            FROM pg_proc p WHERE p.pronamespace = ANY (schema_oids)
            UNION ALL SELECT 'type', t.oid::regtype::text, t.typowner, 'pg_type'::regclass, t.oid
            FROM pg_type t WHERE t.typnamespace = ANY (schema_oids) AND t.typtype IN ('b', 'd', 'e', 'r')
              AND NOT EXISTS (SELECT FROM pg_type e WHERE e.typarray = t.oid)
            UNION ALL SELECT 'collation', c.collname, c.collowner, 'pg_collation'::regclass, c.oid
            FROM pg_collation c WHERE c.collnamespace = ANY (schema_oids)
            UNION ALL SELECT 'conversion', c.conname, c.conowner, 'pg_conversion'::regclass, c.oid
            FROM pg_conversion c WHERE c.connamespace = ANY (schema_oids)
            UNION ALL SELECT 'operator', o.oid::regoperator::text, o.oprowner, 'pg_operator'::regclass, o.oid
            FROM pg_operator o WHERE o.oprnamespace = ANY (schema_oids)
            UNION ALL SELECT 'operator family', f.opfname, f.opfowner, 'pg_opfamily'::regclass, f.oid
            FROM pg_opfamily f WHERE f.opfnamespace = ANY (schema_oids)
            UNION ALL SELECT 'operator class', c.opcname, c.opcowner, 'pg_opclass'::regclass, c.oid
            FROM pg_opclass c WHERE c.opcnamespace = ANY (schema_oids)
            UNION ALL SELECT 'text search configuration', c.cfgname, c.cfgowner, 'pg_ts_config'::regclass, c.oid
            FROM pg_ts_config c WHERE c.cfgnamespace = ANY (schema_oids)
            UNION ALL SELECT 'text search dictionary', d.dictname, d.dictowner, 'pg_ts_dict'::regclass, d.oid
            FROM pg_ts_dict d WHERE d.dictnamespace = ANY (schema_oids)
            UNION ALL SELECT 'statistics object', s.stxname, s.stxowner, 'pg_statistic_ext'::regclass, s.oid
            FROM pg_statistic_ext s WHERE s.stxnamespace = ANY (schema_oids)
            UNION ALL SELECT 'extension', e.extname, e.extowner, 'pg_extension'::regclass, e.oid
            FROM pg_extension e WHERE e.extnamespace = ANY (schema_oids)
        ) o
        WHERE o.owner <> owner_role.oid
          AND NOT EXISTS (SELECT FROM pg_depend d WHERE d.classid = o.cls AND d.objid = o.oid AND d.deptype = 'e')
        ORDER BY 1
    LOOP
        problems := problems || r.problem;
    END LOOP;
    IF array_length(problems, 1) > 0 THEN
        RAISE EXCEPTION 'owner transfer: unexpected objects in scope, review them first: %.', array_to_string(problems, '; ')
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- The plan: database, schemas, then relations, each only if previous_owner still owns it.
    INSERT INTO owner_transfer_plan (kind, object, change, undo)
    SELECT 'database', format('%I', current_database()),
           format('ALTER DATABASE %I OWNER TO %I', current_database(), owner_name),
           format('ALTER DATABASE %I OWNER TO %I', current_database(), previous_name)
    WHERE database_owner = previous_oid;
    INSERT INTO owner_transfer_plan (kind, object, change, undo)
    SELECT 'schema', format('%I', nspname), format('ALTER SCHEMA %I OWNER TO %I', nspname, owner_name),
           format('ALTER SCHEMA %I OWNER TO %I', nspname, previous_name)
    FROM pg_namespace WHERE oid = ANY (schema_oids) AND nspowner = previous_oid ORDER BY nspname;
    INSERT INTO owner_transfer_plan (kind, object, change, undo)
    SELECT k.kind, s.name, format('ALTER %s %s OWNER TO %I', k.command, s.name, owner_name),
           format('ALTER %s %s OWNER TO %I', k.command, s.name, previous_name)
    FROM owner_transfer_scope s
    JOIN (VALUES ('r', 'table', 'TABLE'), ('p', 'table', 'TABLE'), ('v', 'view', 'VIEW'),
                 ('m', 'materialized view', 'MATERIALIZED VIEW'), ('S', 'sequence', 'SEQUENCE')) k(relkind, kind, command)
        ON k.relkind = s.relkind::text
    WHERE s.relowner = previous_oid ORDER BY s.name;

    FOR r IN SELECT change FROM owner_transfer_plan ORDER BY step LOOP
        EXECUTE r.change;
    END LOOP;

    -- Post-check: nothing in scope still belongs to previous_owner, including objects that follow their table.
    IF (SELECT datdba FROM pg_database WHERE datname = current_database()) <> owner_role.oid
       OR EXISTS (SELECT FROM pg_namespace WHERE oid = ANY (schema_oids) AND nspowner <> owner_role.oid)
       OR EXISTS (SELECT FROM pg_class c WHERE (c.relnamespace = ANY (schema_oids) OR c.oid = ANY (table_oids))
                  AND c.relowner = previous_oid
                  AND NOT EXISTS (SELECT FROM pg_depend d WHERE d.classid = 'pg_class'::regclass AND d.objid = c.oid AND d.deptype = 'e'))
       OR EXISTS (SELECT FROM pg_class i JOIN pg_index x ON x.indexrelid = i.oid WHERE x.indrelid = ANY (table_oids)
                  AND i.relowner = previous_oid) THEN
        RAISE EXCEPTION 'owner transfer: post-check failed; an object in scope still belongs to the previous owner.'
            USING ERRCODE = 'internal_error';
    END IF;
END
$$;

\echo owner transfer: changes
SELECT step, kind, object FROM owner_transfer_plan ORDER BY step;
\echo owner transfer: undo statements (keep them until --prepare-database has succeeded)
\pset tuples_only on
\pset format unaligned
SELECT undo || ';' FROM owner_transfer_plan ORDER BY step DESC;
\pset format aligned
\pset tuples_only off

\if :apply
COMMIT;
\echo owner transfer: applied
\else
ROLLBACK;
\echo owner transfer: dry run, rolled back
\endif
