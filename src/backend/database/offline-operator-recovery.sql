-- Offline operator recovery, version 1.
--
-- Lifts one administrative lock from a platform operator when no other operator can sign in to do it from the
-- application. Run it while the application is stopped, as the owner of the auth and audit tables, connected directly
-- (no pooler). Dry run by default; apply=on commits:
--
--     psql -X -q -v ON_ERROR_STOP=1 -v target=<user id> -v lock_id=<lock id> -v incident=<ticket> -v actor=<handle> \
--         -f offline-operator-recovery.sql                                                     (dry run)
--     ... -v peers_unavailable=<ids> -v apply=on -f offline-operator-recovery.sql                 (apply)
--
-- target and lock_id name the incident exactly: the account's active auth."AdministrativeLocks" row, its
-- audit."AuditEvents" AdminLockUser receipt and its latest auth."OwnershipRevocations" receipt must all carry lock_id.
-- incident and actor are short references for the audit record (letters, digits and . _ : # / -, at most 64
-- characters); use a ticket number and a staff handle, never an email, name or secret.
--
-- The database cannot tell whether an operator can actually sign in. The dry run lists every other account that the
-- application counts as an eligible operator. If there are any, apply also needs peers_unavailable set to exactly
-- the printed comma-separated IDs, confirming that none of them can sign in. The count and the IDs are recorded in the audit event.
--
-- Everything runs in one serializable transaction that rolls back unless every check passes and apply is on. The
-- checks: no other client is connected; the inputs are valid; the target is a confirmed account without a pending
-- invitation, with a password or external login, holding a platform-scope role that grants all permissions; the
-- lock, receipt and ownership revocation all match lock_id; the incident is still active. Like the application's
-- unlock, it removes the lock row, clears the lockout and failure count and rotates the concurrency stamp. It also
-- rotates the security stamp and revokes any of the target's refresh tokens, sessions and two-factor challenges that
-- are still live and records one AdminUnlockUser event with no actor account. It never changes passwords, two-factor
-- settings, roles, ownership revocations or workspace data. Running it again after a successful apply, before
-- anything else changes, reports already_recovered and changes nothing. A later lock never matches.

\set ON_ERROR_STOP on
\if :{?apply}
\else
\set apply off
\endif
\if :{?target}
\else
\set target ''
\endif
\if :{?lock_id}
\else
\set lock_id ''
\endif
\if :{?incident}
\else
\set incident ''
\endif
\if :{?actor}
\else
\set actor ''
\endif
\if :{?peers_unavailable}
\else
\set peers_unavailable ''
\endif
BEGIN ISOLATION LEVEL SERIALIZABLE;
SET LOCAL operator_recovery.apply = :'apply';
SET LOCAL operator_recovery.target = :'target';
SET LOCAL operator_recovery.lock_id = :'lock_id';
SET LOCAL operator_recovery.incident = :'incident';
SET LOCAL operator_recovery.actor = :'actor';
SET LOCAL operator_recovery.peers_unavailable = :'peers_unavailable';
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';
SET LOCAL TimeZone = 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
-- Fail if a row security policy would silently hide records from this offline check.
SET LOCAL row_security = off;

-- Take the operator gate before the first snapshot. An offline run must never queue behind application writes.
LOCK TABLE auth."AdministrativeLocks" IN EXCLUSIVE MODE NOWAIT;
LOCK TABLE auth."OwnershipRevocations", auth."Users", auth."Roles", auth."UserRoles", auth."UserLogins",
    auth."RefreshTokens", auth."Sessions", auth."TwoFactorChallenges", audit."AuditEvents" IN SHARE ROW EXCLUSIVE MODE NOWAIT;

CREATE TEMP TABLE operator_recovery_plan (target uuid, lock_id uuid, outcome text, eligible_peers uuid[],
    revoked_refresh_tokens int, revoked_sessions int, revoked_challenges int, receipt uuid) ON COMMIT DROP;

DO $$
DECLARE
    marker CONSTANT text := 'offline-operator-recovery v1';
    reference CONSTANT text := '^[A-Za-z0-9][A-Za-z0-9._:#/-]{0,63}$';
    t CONSTANT timestamptz := transaction_timestamp();
    apply_value CONSTANT text := current_setting('operator_recovery.apply');
    target_text CONSTANT text := current_setting('operator_recovery.target');
    lock_text CONSTANT text := current_setting('operator_recovery.lock_id');
    incident CONSTANT text := current_setting('operator_recovery.incident');
    actor CONSTANT text := current_setting('operator_recovery.actor');
    attested CONSTANT text := current_setting('operator_recovery.peers_unavailable');
    target uuid;
    given_lock uuid;
    u record;
    active_lock uuid;
    revoked_by uuid;
    peers uuid[];
    receipt uuid := pg_catalog.gen_random_uuid();
    n_tokens int;
    n_sessions int;
    n_challenges int;
    others int;
    hidden int;
BEGIN
    IF apply_value NOT IN ('on', 'off') THEN
        RAISE EXCEPTION 'operator recovery: apply must be on or off.' USING ERRCODE = 'invalid_parameter_value';
    END IF;

    -- The owner may not see other logins' backend types. Unknown sessions fail closed,
    -- but need different guidance from a known client (for example during autovacuum).
    SELECT count(*) FILTER (WHERE backend_type = 'client backend'),
           count(*) FILTER (WHERE backend_type IS NULL)
    INTO others, hidden
    FROM pg_catalog.pg_stat_activity
    WHERE datname = current_database() AND pid <> pg_catalog.pg_backend_pid()
      AND leader_pid IS DISTINCT FROM pg_catalog.pg_backend_pid();
    IF others > 0 THEN
        RAISE EXCEPTION 'operator recovery: % other client connection(s) to this database; stop the application first.',
            others USING ERRCODE = 'object_in_use';
    END IF;
    IF hidden > 0 THEN
        RAISE EXCEPTION 'operator recovery: % unidentified connection(s); check for clients or background workers, then retry.',
            hidden USING ERRCODE = 'object_in_use';
    END IF;

    IF NOT pg_catalog.pg_input_is_valid(target_text, 'uuid') OR NOT pg_catalog.pg_input_is_valid(lock_text, 'uuid') THEN
        RAISE EXCEPTION 'operator recovery: target and lock_id must both be user and lock IDs.'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;
    target := target_text::uuid;
    given_lock := lock_text::uuid;

    IF incident !~ reference OR actor !~ reference THEN
        RAISE EXCEPTION 'operator recovery: incident and actor must be short references (letters, digits and . _ : # / -, at most 64).'
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    -- A data-only application login may have sufficient DML grants to take these locks.
    -- The effective role must own every table, including after an authorized SET ROLE.
    IF EXISTS (
        SELECT 1 FROM pg_class c
        WHERE c.oid IN ('auth."AdministrativeLocks"'::regclass, 'auth."OwnershipRevocations"'::regclass,
            'auth."Users"'::regclass, 'auth."Roles"'::regclass, 'auth."UserRoles"'::regclass,
            'auth."UserLogins"'::regclass, 'auth."RefreshTokens"'::regclass, 'auth."Sessions"'::regclass,
            'auth."TwoFactorChallenges"'::regclass, 'audit."AuditEvents"'::regclass)
            AND c.relowner <> current_user::regrole
    ) THEN
        RAISE EXCEPTION 'operator recovery: the effective role must be the table owner.' USING ERRCODE = 'insufficient_privilege';
    END IF;

    SELECT "EmailConfirmed", "InvitedAt", NULLIF("PasswordHash", '') IS NOT NULL AS has_password
    INTO u FROM auth."Users" WHERE "Id" = target;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'operator recovery: no account %.', target USING ERRCODE = 'no_data_found';
    END IF;

    -- Existing operators only: the same role test and eligibility as the application's operator guard.
    IF NOT EXISTS (SELECT 1 FROM auth."UserRoles" ur JOIN auth."Roles" r ON r."Id" = ur."RoleId"
                   WHERE ur."UserId" = target AND r."Scope" = 'Platform' AND r."GrantsAllPermissions") THEN
        RAISE EXCEPTION 'operator recovery: % does not hold a platform operator role.', target
            USING ERRCODE = 'check_violation';
    END IF;
    IF NOT u."EmailConfirmed" OR u."InvitedAt" IS NOT NULL THEN
        RAISE EXCEPTION 'operator recovery: % has an unconfirmed email or a pending invitation.', target
            USING ERRCODE = 'check_violation';
    END IF;
    IF NOT u.has_password AND NOT EXISTS (SELECT 1 FROM auth."UserLogins" l WHERE l."UserId" = target) THEN
        RAISE EXCEPTION 'operator recovery: % has no password or external login to sign in with.', target
            USING ERRCODE = 'check_violation';
    END IF;

    SELECT l."LockId" INTO active_lock FROM auth."AdministrativeLocks" l WHERE l."UserId" = target;
    SELECT r."LockId" INTO revoked_by FROM auth."OwnershipRevocations" r WHERE r."UserId" = target;

    -- Clean repeat: no active lock, the latest incident is still this one, and this file already lifted it.
    IF active_lock IS NULL AND revoked_by = given_lock AND EXISTS (
        SELECT 1 FROM audit."AuditEvents" e
        WHERE e."Action" = 'AdminUnlockUser' AND e."TargetEntityType" = 'User' AND e."TargetEntityId" = target
          AND e."UserId" IS NULL AND e."Metadata" ->> 'source' = marker AND e."Metadata" ->> 'lockId' = given_lock::text) THEN
        INSERT INTO operator_recovery_plan (target, lock_id, outcome) VALUES (target, given_lock, 'already_recovered');
        RETURN;
    END IF;

    -- The exact current incident: active lock, its receipt and the latest ownership revocation agree.
    IF active_lock IS DISTINCT FROM given_lock THEN
        RAISE EXCEPTION 'operator recovery: % has no active administrative lock %.', target, given_lock
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF NOT EXISTS (SELECT 1 FROM audit."AuditEvents" e
                   WHERE e."Id" = given_lock AND e."Action" = 'AdminLockUser'
                     AND e."TargetEntityType" = 'User' AND e."TargetEntityId" = target) THEN
        RAISE EXCEPTION 'operator recovery: lock % has no matching AdminLockUser receipt for %.', given_lock, target
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    IF revoked_by IS DISTINCT FROM given_lock THEN
        RAISE EXCEPTION 'operator recovery: the latest ownership revocation of % is not lock %.', target, given_lock
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;
    -- The active incident is authoritative even when Identity's throttle timestamp was cleared.

    -- Peers the application would count. The database cannot see whether they can sign in.
    SELECT coalesce(array_agg(DISTINCT p."Id" ORDER BY p."Id"), '{}') INTO peers
    FROM auth."UserRoles" ur
    JOIN auth."Roles" r ON r."Id" = ur."RoleId" AND r."Scope" = 'Platform' AND r."GrantsAllPermissions"
    JOIN auth."Users" p ON p."Id" = ur."UserId" AND p."EmailConfirmed" AND p."InvitedAt" IS NULL
    WHERE p."Id" <> target AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" l WHERE l."UserId" = p."Id");
    IF apply_value = 'on' AND attested IS DISTINCT FROM array_to_string(peers, ',') THEN
        RAISE EXCEPTION 'operator recovery: review the current peers and confirm the exact IDs in peers_unavailable.'
            USING ERRCODE = 'check_violation';
    END IF;

    -- Old credentials stay dead: the lock revoked them, and anything still live is revoked with the change.
    UPDATE auth."RefreshTokens" SET "Invalidated" = true WHERE "UserId" = target AND NOT "Invalidated" AND "ExpiredAt" > t;
    GET DIAGNOSTICS n_tokens = ROW_COUNT;
    UPDATE auth."Sessions" SET "RevokedAt" = t WHERE "UserId" = target AND "RevokedAt" IS NULL AND "ExpiresAt" > t;
    GET DIAGNOSTICS n_sessions = ROW_COUNT;
    UPDATE auth."TwoFactorChallenges" SET "Used" = true WHERE "UserId" = target AND NOT "Used" AND "ExpiresAt" > t;
    GET DIAGNOSTICS n_challenges = ROW_COUNT;

    -- The application's unlock, plus a new security stamp so nothing issued before this change validates.
    -- Any string is a valid stamp; the application compares it, never parses it.
    DELETE FROM auth."AdministrativeLocks" WHERE "UserId" = target AND "LockId" = given_lock;
    UPDATE auth."Users" SET "LockoutEnd" = NULL, "AccessFailedCount" = 0,
        "SecurityStamp" = upper(replace(pg_catalog.gen_random_uuid()::text, '-', '')),
        "ConcurrencyStamp" = pg_catalog.gen_random_uuid()::text
    WHERE "Id" = target;

    INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
    VALUES (receipt, NULL, 'AdminUnlockUser', 'User', target,
            pg_catalog.jsonb_build_object(
                'lockId', given_lock, 'source', marker, 'incident', incident, 'actor', actor,
                'databaseLogin', session_user::text, 'databaseRole', current_user::text,
                'eligiblePeers', to_jsonb(peers),
                'peersAttested', cardinality(peers) > 0,
                'revokedCredentials', n_tokens + n_sessions + n_challenges,
                'authorityScope', 'platform'),
            t);

    -- Post-check: the lock is gone and the ownership revocation survives, as after an application unlock.
    IF NOT EXISTS (SELECT 1 FROM audit."AuditEvents" WHERE "Id" = receipt AND "Action" = 'AdminUnlockUser'
                   AND "TargetEntityId" = target AND "Metadata" ->> 'lockId' = given_lock::text)
       OR EXISTS (SELECT 1 FROM auth."AdministrativeLocks" WHERE "UserId" = target)
       OR EXISTS (SELECT 1 FROM auth."Sessions" WHERE "UserId" = target AND "RevokedAt" IS NULL AND "ExpiresAt" > t)
       OR EXISTS (SELECT 1 FROM auth."RefreshTokens" WHERE "UserId" = target AND NOT "Invalidated" AND "ExpiredAt" > t)
       OR EXISTS (SELECT 1 FROM auth."TwoFactorChallenges" WHERE "UserId" = target AND NOT "Used" AND "ExpiresAt" > t)
       OR (SELECT "LockId" FROM auth."OwnershipRevocations" WHERE "UserId" = target) IS DISTINCT FROM given_lock THEN
        RAISE EXCEPTION 'operator recovery: post-check failed.' USING ERRCODE = 'internal_error';
    END IF;

    INSERT INTO operator_recovery_plan VALUES (target, given_lock, 'recover', peers, n_tokens, n_sessions,
        n_challenges, receipt);
END
$$;

\x on
SELECT target, lock_id, outcome, array_to_string(eligible_peers, ',') AS eligible_peers,
       revoked_refresh_tokens, revoked_sessions, revoked_challenges, receipt
FROM operator_recovery_plan;
\x off

\if :apply
COMMIT;
\echo operator recovery: applied
\else
ROLLBACK;
\echo operator recovery: dry run, rolled back
\endif
