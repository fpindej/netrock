-- Expired workspace invitation cleanup, version 1.
--
-- Erases workspace invitations, and with them the addresses owners entered, once they have been expired for more than
-- 24 hours: a row is removed when "ExpiresAt" < statement_timestamp() - interval '24 hours'. Invitations last 72 hours,
-- so rows become eligible about 96 hours after issuance. The 24 hours absorb clock differences between the application and the
-- database. The predicate is fixed. Run it connected as the dedicated owner login of auth."WorkspaceInvitations", the
-- one database preparation uses, in one session that stops at the first error:
--
--     psql -X -q -v ON_ERROR_STOP=1 -f expired-invitation-cleanup.sql
--
-- It is operator maintenance outside the application: nothing in the application runs it, and the application gains no
-- capability from it. Schedule it yourself if you want it to repeat. It may run while the application serves traffic.
-- Choose a quiet window. The 5s lock timeout bounds each lock acquisition, not the delay for other sessions.
-- The cleanup statement has a separate 60s timeout. The exclusive lock lasts until the transaction ends.
-- The count notice precedes commit. If the commit outcome is unknown, it is safe to rerun with the current cutoff.
--
-- The table keeps forced row security throughout. The owner sees no invitation under the managed policies, so the run
-- adds two temporary policies for the current role only, one to read and one to delete rows past the cutoff, deletes
-- with the same fixed predicate, drops both policies and requires every policy and the table's row security flags and
-- grants to match their state before the run. All of it is one transaction under that lock: other sessions never see
-- the temporary policies, and a transaction abort rolls them back with the deletion.
--
-- It refuses to run unless the current role owns an ordinary table without inheritance that enables and forces row
-- security and subjects the current role to it (a superuser or BYPASSRLS role is refused), the expiry column is a
-- timestamp with time zone and the installed policies are the five permissive policies named and marked by
-- workspace-invitation-row-security v1 and no others (verify-workspace-invitations.sql checks their definitions; the
-- fixed predicate bounds the deletion regardless). It reports only the number of removed invitations, never an address or ID. It
-- writes no receipt, changes no account, membership or workspace receipt, and never touches unexpired invitations.

BEGIN;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '60s';
SET LOCAL TimeZone = 'UTC';
SET LOCAL row_security = on;
-- The managed policies match nothing for an unscoped session. Clear every key they read so none can widen this run.
SET LOCAL app.tenant_id = '';
SET LOCAL app.account_id = '';
SET LOCAL app.platform_directory = '';
SET LOCAL app.invitation_owner = '';
SET LOCAL app.invitation = '';

-- Resolve and lock the table before any check. A missing table or a busy table aborts here.
LOCK TABLE auth."WorkspaceInvitations" IN ACCESS EXCLUSIVE MODE;

DO $cleanup$
DECLARE
    marker CONSTANT text := 'workspace-invitation-row-security v1';
    managed CONSTANT text[] := ARRAY['account_read', 'owner_issue', 'tenant_lock', 'tenant_read', 'tenant_remove'];
    target CONSTANT regclass := 'auth."WorkspaceInvitations"'::regclass;
    before_state text;
    after_state text;
    eligible bigint;
    removed bigint;
BEGIN
    IF (SELECT c.relowner FROM pg_class c WHERE c.oid = target)
       IS DISTINCT FROM (SELECT r.oid FROM pg_roles r WHERE r.rolname = current_user) THEN
        RAISE EXCEPTION 'Run this file as the owner of auth."WorkspaceInvitations", not %.', current_user
            USING ERRCODE = 'insufficient_privilege';
    END IF;

    IF EXISTS (
        SELECT 1 FROM pg_class c
        WHERE c.oid = target
          AND (c.relkind <> 'r' OR NOT (c.relrowsecurity AND c.relforcerowsecurity)
               OR EXISTS (SELECT 1 FROM pg_inherits i WHERE c.oid IN (i.inhparent, i.inhrelid)))
    ) OR NOT row_security_active(target) THEN
        RAISE EXCEPTION 'Expired invitation cleanup requires an ordinary table with forced row security that applies to %.',
            current_user USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    IF (SELECT a.atttypid FROM pg_attribute a
        WHERE a.attrelid = target AND a.attname = 'ExpiresAt' AND NOT a.attisdropped)
       IS DISTINCT FROM 'timestamptz'::regtype THEN
        RAISE EXCEPTION 'Expired invitation cleanup requires "ExpiresAt" as timestamp with time zone.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- Exactly the managed set: a restrictive policy could hide eligible rows, and any other policy means the table is
    -- not the one this file was written for.
    IF (SELECT coalesce(array_agg(p.polname::text ORDER BY p.polname::text COLLATE "C"), '{}')
        FROM pg_policy p
        WHERE p.polrelid = target AND p.polpermissive AND obj_description(p.oid, 'pg_policy') = marker) <> managed
       OR (SELECT count(*) FROM pg_policy p WHERE p.polrelid = target) <> cardinality(managed) THEN
        RAISE EXCEPTION 'Expired invitation cleanup requires exactly the % policies.', marker
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- Row security flags, grants and every policy with its identity, definition and marker.
    SELECT concat_ws(E'\n', c.relrowsecurity::text, c.relforcerowsecurity::text, c.relacl::text,
               (SELECT string_agg(concat_ws('|', p.oid::text, p.polname, p.polcmd::text, p.polpermissive::text,
                       p.polroles::text, pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid),
                       obj_description(p.oid, 'pg_policy')), E'\n' ORDER BY p.polname)
                FROM pg_policy p WHERE p.polrelid = c.oid))
    INTO before_state FROM pg_class c WHERE c.oid = target;

    -- Visible only to this role and only inside this transaction. Created and dropped under the exclusive lock.
    CREATE POLICY expired_cleanup_read ON auth."WorkspaceInvitations" FOR SELECT TO CURRENT_USER
        USING ("ExpiresAt" < statement_timestamp() - interval '24 hours');
    CREATE POLICY expired_cleanup_remove ON auth."WorkspaceInvitations" FOR DELETE TO CURRENT_USER
        USING ("ExpiresAt" < statement_timestamp() - interval '24 hours');

    -- statement_timestamp() is the start of this DO statement, so the count, the policies and the deletion share one
    -- cutoff.
    SELECT count(*) INTO eligible FROM auth."WorkspaceInvitations";
    DELETE FROM auth."WorkspaceInvitations" WHERE "ExpiresAt" < statement_timestamp() - interval '24 hours';
    GET DIAGNOSTICS removed = ROW_COUNT;
    IF removed <> eligible OR EXISTS (SELECT 1 FROM auth."WorkspaceInvitations") THEN
        RAISE EXCEPTION 'Expired invitation cleanup removed a different number of rows than it found.'
            USING ERRCODE = 'internal_error';
    END IF;

    DROP POLICY expired_cleanup_read ON auth."WorkspaceInvitations";
    DROP POLICY expired_cleanup_remove ON auth."WorkspaceInvitations";

    SELECT concat_ws(E'\n', c.relrowsecurity::text, c.relforcerowsecurity::text, c.relacl::text,
               (SELECT string_agg(concat_ws('|', p.oid::text, p.polname, p.polcmd::text, p.polpermissive::text,
                       p.polroles::text, pg_get_expr(p.polqual, p.polrelid), pg_get_expr(p.polwithcheck, p.polrelid),
                       obj_description(p.oid, 'pg_policy')), E'\n' ORDER BY p.polname)
                FROM pg_policy p WHERE p.polrelid = c.oid))
    INTO after_state FROM pg_class c WHERE c.oid = target;
    IF after_state IS DISTINCT FROM before_state THEN
        RAISE EXCEPTION 'Expired invitation cleanup could not restore the invitation policies.'
            USING ERRCODE = 'internal_error';
    END IF;

    RAISE NOTICE 'Expired invitation cleanup v1 removed % invitation(s).', removed;
END
$cleanup$;

COMMIT;
