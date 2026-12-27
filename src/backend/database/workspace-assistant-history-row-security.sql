-- Workspace assistant history row security, version 2.
--
-- Forces row security on auth."WorkspaceConversations" and auth."WorkspaceExchanges". Run it as the role that owns
-- both tables, after migrations and after workspace-directory-row-security.sql, in one session that stops at the first
-- error (for a NOLOGIN owner, SET ROLE to it first):
--
--     psql -X -v ON_ERROR_STOP=1 -f workspace-assistant-history-row-security.sql
--
-- Owner preparation should then grant the runtime login SELECT, INSERT, UPDATE and DELETE on conversations and SELECT
-- and INSERT only on exchanges. The SQL itself does not create roles, grant privileges or verify the runtime login.
-- A superuser or BYPASSRLS login ignores these policies, and an owner can drop them, so the runtime login must not own
-- the tables.
--
-- The file runs in one transaction and changes nothing unless every check passes. It refuses to run when a table is
-- missing, when the current role does not own it, or when any other policy, permissive or restrictive, remains on it.
-- Only policies marked with this version or version 1 may be replaced. A restrictive policy could hide an occupied slot from the
-- slot allocation or a conversation from its owner, so it must be dropped before this file runs.
--
-- Scope: history is private to one exact membership. A row is visible and writable only while a transaction sets
-- app.tenant_id, never app.account_id or app.platform_directory, and also binds app.history_membership_id to the row's
-- membership, both with set_config(..., true). The binding helper refuses a value left on a pooled connection.
-- Exchanges are immutable: they have no UPDATE or DELETE policy and leave only with their conversation, through the
-- cascading foreign keys that PostgreSQL runs as the table owner outside row security. Removing a membership removes
-- its history the same way.
--
-- Retention: a system transaction that sets only app.history_purge_days, a whole number of days from 1 to 365, with
-- set_config(..., true) may delete conversations whose "UpdatedAt" is more than that many 24-hour days before the
-- database statement time, in every workspace and whatever the membership's state. It never gains SELECT, so a DELETE
-- that reads a column, in a WHERE or RETURNING clause, removes nothing: the purge is the literal statement
--
--     DELETE FROM auth."WorkspaceConversations"
--
-- and its exchanges follow through the cascade. Any directory or history selector beside it, a malformed value or a
-- value out of range matches nothing without raising, so member deletes keep working. The runtime helper also refuses
-- a value left on a pooled connection and a connection that row security does not restrict, and before binding the value
-- it runs verify-workspace-assistant-history.sql in the same transaction, so it refuses to purge under any changed
-- policy, grant or login and deletes nothing. Its lock on conversations keeps policy and row security changes there out
-- until the purge commits; grants and role attributes are checked as of that moment.
--
-- Version 2 adds history_purge. Rerunning it over version 1 replaces the managed policies in place.

BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';

-- Resolve and lock both tables before checking ownership or replacing a policy. A missing table aborts here.
LOCK TABLE auth."WorkspaceConversations", auth."WorkspaceExchanges" IN ACCESS EXCLUSIVE MODE;

DO $$
DECLARE
    target pg_catalog.regclass;
    installed record;
BEGIN
    FOREACH target IN ARRAY ARRAY['auth."WorkspaceConversations"'::pg_catalog.regclass,
                                  'auth."WorkspaceExchanges"'::pg_catalog.regclass]
    LOOP
        IF (SELECT c.relowner FROM pg_catalog.pg_class c WHERE c.oid = target)
           <> (SELECT r.oid FROM pg_catalog.pg_roles r WHERE r.rolname = current_user) THEN
            RAISE EXCEPTION 'Run this file as the owner of %, not %.', target, current_user
                USING ERRCODE = 'insufficient_privilege';
        END IF;

        IF EXISTS (
            SELECT 1 FROM pg_catalog.pg_class c
            WHERE c.oid = target
              AND (c.relkind <> 'r' OR EXISTS (
                  SELECT 1 FROM pg_catalog.pg_inherits i WHERE c.oid IN (i.inhparent, i.inhrelid)))
        ) THEN
            RAISE EXCEPTION 'Workspace assistant history policies require ordinary tables without inheritance.'
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;

        -- A restrictive policy or a policy from another version must never be silently replaced, and no unmanaged
        -- policy, permissive or restrictive, may stay next to the managed set.
        FOR installed IN
            SELECT p.polname, p.polpermissive, pg_catalog.obj_description(p.oid, 'pg_policy') AS marker
            FROM pg_catalog.pg_policy p
            WHERE p.polrelid = target
            ORDER BY p.polname
        LOOP
            IF installed.polname::text IN ('history_read', 'history_insert', 'history_update', 'history_delete',
                                           'history_purge') THEN
                IF NOT installed.polpermissive
                   OR installed.marker IS NULL
                   OR installed.marker NOT IN ('workspace-assistant-history-row-security v1',
                                               'workspace-assistant-history-row-security v2') THEN
                    RAISE EXCEPTION 'Refusing to replace policy % on %.', installed.polname, target
                        USING ERRCODE = 'object_not_in_prerequisite_state';
                END IF;
                EXECUTE pg_catalog.format('DROP POLICY %I ON %s', installed.polname, target);
            ELSIF installed.polpermissive THEN
                RAISE EXCEPTION 'Unexpected permissive policy % on % would widen workspace assistant history access.',
                    pg_catalog.quote_ident(installed.polname), target
                    USING ERRCODE = 'object_not_in_prerequisite_state';
            ELSE
                RAISE EXCEPTION 'Unexpected restrictive policy % on % could hide workspace assistant history.',
                    pg_catalog.quote_ident(installed.polname), target
                    USING ERRCODE = 'object_not_in_prerequisite_state';
            END IF;
        END LOOP;
    END LOOP;
END $$;

-- The tenant key matches the workspace directory: null, and so no rows, unless app.tenant_id is the only directory
-- selector set. The membership comparison is textual, so a malformed setting matches nothing instead of raising a cast
-- error, and an empty setting matches nothing. The check constraints keep the empty GUID out of every key.
ALTER TABLE auth."WorkspaceConversations" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceConversations" FORCE ROW LEVEL SECURITY;
CREATE POLICY history_read ON auth."WorkspaceConversations" FOR SELECT
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND "MembershipId"::pg_catalog.text
               = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''));
CREATE POLICY history_insert ON auth."WorkspaceConversations" FOR INSERT
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
                AND "MembershipId"::pg_catalog.text
                    = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''));
CREATE POLICY history_update ON auth."WorkspaceConversations" FOR UPDATE
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND "MembershipId"::pg_catalog.text
               = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''))
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
                AND "MembershipId"::pg_catalog.text
                    = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''));
CREATE POLICY history_delete ON auth."WorkspaceConversations" FOR DELETE
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND "MembershipId"::pg_catalog.text
               = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''));

-- Retention purge. Days are matched textually before the cast, so only 1 to 365 reach it, and 24-hour days keep the
-- cutoff independent of the session time zone. statement_timestamp() is the database clock, not a caller's value.
CREATE POLICY history_purge ON auth."WorkspaceConversations" FOR DELETE
    USING ("UpdatedAt" < pg_catalog.statement_timestamp()
               - CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.tenant_id', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.owner_offer', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.invitation_owner', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.invitation', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.history_membership_id', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.directory_transaction', true), '') IS NULL
                           AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                           AND pg_catalog.current_setting('app.history_purge_days', true)
                               ~ '^([1-9]|[1-9][0-9]|[12][0-9][0-9]|3[0-5][0-9]|36[0-5])$'
                      THEN pg_catalog.current_setting('app.history_purge_days', true)::pg_catalog.int4 * 24
                           * '1 hour'::pg_catalog.interval END);

ALTER TABLE auth."WorkspaceExchanges" ENABLE ROW LEVEL SECURITY;
ALTER TABLE auth."WorkspaceExchanges" FORCE ROW LEVEL SECURITY;
CREATE POLICY history_read ON auth."WorkspaceExchanges" FOR SELECT
    USING ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                  AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                             THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
           AND "MembershipId"::pg_catalog.text
               = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''));
CREATE POLICY history_insert ON auth."WorkspaceExchanges" FOR INSERT
    WITH CHECK ("TenantId" = CASE WHEN NULLIF(pg_catalog.current_setting('app.account_id', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.platform_directory', true), '') IS NULL
                                       AND NULLIF(pg_catalog.current_setting('app.support_grant', true), '') IS NULL
                                  THEN NULLIF(pg_catalog.current_setting('app.tenant_id', true), '')::pg_catalog.uuid END
                AND "MembershipId"::pg_catalog.text
                    = NULLIF(pg_catalog.current_setting('app.history_membership_id', true), ''));

-- Version marker for later drift checks.
COMMENT ON POLICY history_read ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
COMMENT ON POLICY history_insert ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
COMMENT ON POLICY history_update ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
COMMENT ON POLICY history_delete ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
COMMENT ON POLICY history_purge ON auth."WorkspaceConversations" IS 'workspace-assistant-history-row-security v2';
COMMENT ON POLICY history_read ON auth."WorkspaceExchanges" IS 'workspace-assistant-history-row-security v2';
COMMENT ON POLICY history_insert ON auth."WorkspaceExchanges" IS 'workspace-assistant-history-row-security v2';

COMMIT;
