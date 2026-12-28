-- Assistant funding row security, version 1.
-- Run after migrations as the table owner. The runtime can select, insert and update
-- in a single workspace only. Revoke erases the key in place. Only a workspace
-- deletion cascades to these tables. Never allow platform or account sessions.
BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';
LOCK TABLE auth."AssistantWorkspaceKeys", auth."AssistantFundingUsage" IN ACCESS EXCLUSIVE MODE;

DO $install$
DECLARE
    target regclass;
    installed record;
    marker CONSTANT text := 'assistant-funding-row-security v1';
    predicate CONSTANT text := $expr$"TenantId" = CASE
        WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
         AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
         AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
        THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END$expr$;
BEGIN
    FOREACH target IN ARRAY ARRAY['auth."AssistantWorkspaceKeys"'::regclass, 'auth."AssistantFundingUsage"'::regclass]
    LOOP
        IF NOT EXISTS (SELECT FROM pg_class c WHERE c.oid = target AND c.relowner = current_user::regrole
            AND c.relkind = 'r' AND NOT EXISTS (SELECT FROM pg_inherits WHERE c.oid IN (inhparent, inhrelid))) THEN
            RAISE EXCEPTION 'An ordinary table owned by the installer is required for %.', target
                USING ERRCODE = 'insufficient_privilege';
        END IF;
        FOR installed IN SELECT polname, polpermissive, obj_description(oid, 'pg_policy') AS version
            FROM pg_policy WHERE polrelid = target
        LOOP
            IF installed.polname NOT IN ('tenant_read', 'tenant_insert', 'tenant_update')
               OR NOT installed.polpermissive OR installed.version IS DISTINCT FROM marker THEN
                RAISE EXCEPTION 'Unexpected policy % on %.', installed.polname, target
                    USING ERRCODE = 'object_not_in_prerequisite_state';
            END IF;
            EXECUTE format('DROP POLICY %I ON %s', installed.polname, target);
        END LOOP;
        EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY', target);
        EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY', target);
        EXECUTE format('CREATE POLICY tenant_read ON %s FOR SELECT USING (%s)', target, predicate);
        EXECUTE format('CREATE POLICY tenant_insert ON %s FOR INSERT WITH CHECK (%s)', target, predicate);
        EXECUTE format('CREATE POLICY tenant_update ON %s FOR UPDATE USING (%s) WITH CHECK (%s)', target, predicate, predicate);
        EXECUTE format('COMMENT ON POLICY tenant_read ON %s IS %L', target, marker);
        EXECUTE format('COMMENT ON POLICY tenant_insert ON %s IS %L', target, marker);
        EXECUTE format('COMMENT ON POLICY tenant_update ON %s IS %L', target, marker);
    END LOOP;
END
$install$;
COMMIT;
