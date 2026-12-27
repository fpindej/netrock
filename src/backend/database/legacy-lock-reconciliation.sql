-- Legacy lock reconciliation, version 1.
--
-- Before #600, auth."Users"."LockoutEnd" recorded both automatic sign-in throttling and administrator locks. This file
-- turns an operator's explicit decision for each currently locked login into the explicit administrative lock state:
-- a lock and ownership revocation sharing one new audit receipt. Run it once the schema is
-- upgraded, while the application is stopped, as the database owner, with the
-- decisions from legacy-lock-worklist.sql on standard input:
--
--     psql -X -q -v ON_ERROR_STOP=1 -f legacy-lock-reconciliation.sql < decisions.csv               (dry run)
--     psql -X -q -v ON_ERROR_STOP=1 -v apply=on -f legacy-lock-reconciliation.sql < decisions.csv   (apply)
--
-- Input: CSV with the header user_id,lockout_end,decision and one row for every login locked now. decision is
-- exactly administrative or temporary; user_id and lockout_end must match the account as observed. administrative
-- imports a lock with a fresh receipt. Wait out all active throttles before export. Only an inactive timestamp
-- on a lockout-disabled login can remain temporary at cutover. Pass -v revoke_sessions=on
-- to invalidate live credentials atomically with the import. Otherwise live credentials stop the run.
--
-- Everything runs in one transaction that rolls back unless every check passes and apply is on. The checks: no other
-- client is connected to the database; both incident tables have the expected shape; every row is complete, valid
-- and unique; the decisions cover exactly the logins locked now, with the observed lockout end; administrative only
-- where lockout is enabled, temporary only where disabled; no live credentials remain; and at least one
-- eligible platform operator remains outside the administrative set. The only accepted prior states are two
-- empty incident tables with no receipt from this file (import), or exactly the administrative set with its
-- matching receipts (clean repeat, changes nothing). Anything else is drift and stops the run.

\set ON_ERROR_STOP on
\if :{?apply}
\else
\set apply off
\endif
\if :{?revoke_sessions}
\else
\set revoke_sessions off
\endif
BEGIN ISOLATION LEVEL SERIALIZABLE;
SET LOCAL legacy_lock.revoke_sessions = :'revoke_sessions';
-- Checked in the main block: apply must be exactly on or off.
SET LOCAL legacy_lock.apply = :'apply';
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL lock_timeout = '10s';
SET LOCAL TimeZone = 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
-- Fail if a row security policy would silently hide records from this offline check.
SET LOCAL row_security = off;

-- Fail immediately if a concurrent writer holds a conflicting lock.
LOCK TABLE auth."AdministrativeLocks", auth."OwnershipRevocations", auth."Users", auth."Roles", auth."UserRoles", auth."RefreshTokens", auth."Sessions",
    auth."TwoFactorChallenges", audit."AuditEvents" IN SHARE ROW EXCLUSIVE MODE NOWAIT;

CREATE TEMP TABLE legacy_lock_input (line bigint GENERATED ALWAYS AS IDENTITY, user_id text, lockout_end text,
    decision text) ON COMMIT DROP;
\copy legacy_lock_input (user_id, lockout_end, decision) FROM pstdin WITH (FORMAT csv, HEADER match)

CREATE TEMP TABLE legacy_lock_plan (user_id uuid PRIMARY KEY, lockout_end timestamptz NOT NULL,
    decision text NOT NULL, outcome text NOT NULL, lock_id uuid) ON COMMIT DROP;

CREATE OR REPLACE FUNCTION pg_temp.legacy_lock_check_clients() RETURNS void LANGUAGE plpgsql AS $$
DECLARE
    existing int;
BEGIN
    -- Offline: the application and every other client are disconnected. Without pg_read_all_stats, another role's
    -- session shows a NULL backend_type, so a hidden row counts as a client.
    PERFORM pg_catalog.pg_stat_clear_snapshot();
    SELECT count(*) INTO existing FROM pg_catalog.pg_stat_activity
    WHERE datname = current_database() AND pid <> pg_catalog.pg_backend_pid()
      AND leader_pid IS DISTINCT FROM pg_catalog.pg_backend_pid()
      AND (backend_type IS NULL OR backend_type = 'client backend');
    IF existing > 0 THEN
        RAISE EXCEPTION 'legacy lock reconciliation: % other client connection(s) to this database; stop the application first.',
            existing USING ERRCODE = 'object_in_use';
    END IF;
END
$$;

DO $$
DECLARE
    marker CONSTANT text := 'legacy-lock-reconciliation v1';
    t CONSTANT timestamptz := transaction_timestamp();
    locks regclass;
    users CONSTANT oid := 'auth."Users"'::regclass;
    bad text;
    existing int;
    matched int;
    admin_count int;
    audit_events CONSTANT oid := 'audit."AuditEvents"'::regclass;
BEGIN
    IF current_setting('legacy_lock.apply') NOT IN ('on', 'off') THEN
        RAISE EXCEPTION 'legacy lock reconciliation: apply must be on or off.' USING ERRCODE = 'invalid_parameter_value';
    END IF;

    IF current_setting('legacy_lock.revoke_sessions') NOT IN ('on', 'off') THEN
        RAISE EXCEPTION 'legacy lock reconciliation: revoke_sessions must be on or off.' USING ERRCODE = 'invalid_parameter_value';
    END IF;

    PERFORM pg_temp.legacy_lock_check_clients();

    -- Shape: exactly "UserId" uuid primary key referencing auth."Users"("Id") on delete cascade, "LockId" uuid unique.
    FOREACH locks IN ARRAY ARRAY['auth."AdministrativeLocks"'::regclass, 'auth."OwnershipRevocations"'::regclass] LOOP
        IF (SELECT string_agg(a.attname || ' ' || pg_catalog.format_type(a.atttypid, a.atttypmod) || ' ' || a.attnotnull, ', '
                              ORDER BY a.attname)
            FROM pg_catalog.pg_attribute a WHERE a.attrelid = locks AND a.attnum > 0 AND NOT a.attisdropped)
               IS DISTINCT FROM 'LockId uuid true, UserId uuid true'
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint c WHERE c.conrelid = locks AND c.contype = 'p'
                          AND c.conkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute WHERE attrelid = locks AND attname = 'UserId')])
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_index i WHERE i.indrelid = locks AND i.indisunique AND i.indisvalid
                          AND i.indpred IS NULL AND i.indexprs IS NULL
                          AND i.indnatts = 1
                          AND i.indkey[0] = (SELECT attnum FROM pg_catalog.pg_attribute WHERE attrelid = locks AND attname = 'LockId'))
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint c WHERE c.conrelid = locks AND c.contype = 'f'
                          AND c.convalidated AND c.confrelid = users AND c.confdeltype = 'c'
                          AND c.conkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute WHERE attrelid = locks AND attname = 'UserId')]
                          AND c.confkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute WHERE attrelid = users AND attname = 'Id')])
           OR NOT EXISTS (SELECT 1 FROM pg_catalog.pg_constraint c WHERE c.conrelid = locks AND c.contype = 'f'
                          AND c.convalidated AND c.confrelid = audit_events AND c.confdeltype = 'r'
                          AND c.conkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute WHERE attrelid = locks AND attname = 'LockId')]
                          AND c.confkey = ARRAY[(SELECT attnum FROM pg_catalog.pg_attribute WHERE attrelid = audit_events AND attname = 'Id')])
        THEN
            RAISE EXCEPTION 'legacy lock reconciliation: % does not have the expected shape.', locks
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
    END LOOP;

    -- Complete and valid rows.
    SELECT string_agg(r.line::text, ', ' ORDER BY r.line) INTO bad FROM legacy_lock_input r
    WHERE r.user_id IS NULL OR r.lockout_end IS NULL OR r.decision IS NULL
       OR NOT pg_catalog.pg_input_is_valid(r.user_id, 'uuid')
       OR NOT pg_catalog.pg_input_is_valid(r.lockout_end, 'timestamptz')
       OR r.decision NOT IN ('administrative', 'temporary');
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'legacy lock reconciliation: incomplete or invalid decision rows (data rows %).', bad
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    SELECT string_agg(u::text, ', ') INTO bad FROM (
        SELECT user_id::uuid AS u FROM legacy_lock_input GROUP BY 1 HAVING count(*) > 1) d;
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'legacy lock reconciliation: duplicate decisions for %.', bad
            USING ERRCODE = 'unique_violation';
    END IF;

    INSERT INTO legacy_lock_plan (user_id, lockout_end, decision, outcome)
    SELECT user_id::uuid, lockout_end::timestamptz, decision, 'pending' FROM legacy_lock_input;

    -- Stale: unknown account, different lockout end, or no longer locked.
    SELECT string_agg(p.user_id::text, ', ' ORDER BY p.user_id) INTO bad
    FROM legacy_lock_plan p LEFT JOIN auth."Users" u ON u."Id" = p.user_id
    WHERE u."Id" IS NULL OR u."LockoutEnd" IS DISTINCT FROM p.lockout_end OR u."LockoutEnd" < t;
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'legacy lock reconciliation: stale decisions (account missing, lockout end changed or expired) for %.', bad
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    SELECT string_agg(u."Id"::text, ', ' ORDER BY u."Id") INTO bad
    FROM auth."Users" u
    WHERE u."LockoutEnd" >= t AND NOT EXISTS (SELECT 1 FROM legacy_lock_plan p WHERE p.user_id = u."Id");
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'legacy lock reconciliation: no decision for locked logins %.', bad
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    SELECT string_agg(p.user_id::text, ', ' ORDER BY p.user_id) INTO bad
    FROM legacy_lock_plan p JOIN auth."Users" u ON u."Id" = p.user_id
    WHERE p.decision = 'administrative' AND NOT u."LockoutEnabled";
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'legacy lock reconciliation: administrative decision where lockout is disabled for %.', bad
            USING ERRCODE = 'invalid_parameter_value';
    END IF;

    -- Prior state: empty with no receipt of ours, or exactly the administrative set with matching receipts.
    SELECT count(*) INTO admin_count FROM legacy_lock_plan WHERE decision = 'administrative';
    SELECT count(*) INTO existing FROM auth."AdministrativeLocks";
    SELECT count(*) INTO matched
    FROM auth."AdministrativeLocks" l
    JOIN legacy_lock_plan p ON p.user_id = l."UserId" AND p.decision = 'administrative'
    JOIN audit."AuditEvents" e ON e."Id" = l."LockId"
    WHERE e."Action" = 'AdminLockUser' AND e."TargetEntityType" = 'User' AND e."TargetEntityId" = l."UserId"
      AND e."UserId" IS NULL AND e."Metadata" ->> 'source' = marker
      AND (e."Metadata" ->> 'lockoutEnd')::timestamptz = p.lockout_end;
    IF existing = 0 THEN
        IF EXISTS (SELECT 1 FROM audit."AuditEvents" e WHERE e."Metadata" ->> 'source' = marker) THEN
            RAISE EXCEPTION 'legacy lock reconciliation: receipts from an earlier run exist but auth."AdministrativeLocks" is empty.'
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
        IF EXISTS (SELECT 1 FROM auth."OwnershipRevocations") THEN
            RAISE EXCEPTION 'legacy lock reconciliation: unexpected ownership revocation before import.'
                USING ERRCODE = 'object_not_in_prerequisite_state';
        END IF;
        UPDATE legacy_lock_plan SET outcome = CASE decision WHEN 'administrative' THEN 'import' ELSE 'none' END;
    ELSIF existing = admin_count AND matched = admin_count
          AND NOT EXISTS (SELECT 1 FROM audit."AuditEvents" e WHERE e."Metadata" ->> 'source' = marker
                          AND NOT EXISTS (SELECT 1 FROM auth."AdministrativeLocks" l WHERE l."LockId" = e."Id")) THEN
        UPDATE legacy_lock_plan p SET outcome = CASE p.decision WHEN 'administrative' THEN 'present' ELSE 'none' END,
            lock_id = (SELECT l."LockId" FROM auth."AdministrativeLocks" l WHERE l."UserId" = p.user_id);
    ELSE
        RAISE EXCEPTION 'legacy lock reconciliation: auth."AdministrativeLocks" holds % row(s), % matching this file''s receipts for % administrative decision(s).',
            existing, matched, admin_count USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- A long administrative lock mislabeled temporary would leave an unusable account
    -- eligible as a replacement operator. Require actual expiry instead of inferring intent
    -- from an installation-specific throttle interval. This also covers future promotions.
    SELECT string_agg(p.user_id::text, ', ' ORDER BY p.user_id) INTO bad
    FROM legacy_lock_plan p JOIN auth."Users" u ON u."Id" = p.user_id
    WHERE p.decision = 'temporary' AND u."LockoutEnabled";
    IF bad IS NOT NULL THEN
        RAISE EXCEPTION 'legacy lock reconciliation: effective temporary lockout for %. Wait for expiry and export again.', bad
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    IF current_setting('legacy_lock.revoke_sessions') = 'on' THEN
        UPDATE auth."RefreshTokens" SET "Invalidated" = true WHERE NOT "Invalidated" AND "ExpiredAt" > t;
        UPDATE auth."Sessions" SET "RevokedAt" = t WHERE "RevokedAt" IS NULL AND "ExpiresAt" > t;
        UPDATE auth."TwoFactorChallenges" SET "Used" = true WHERE NOT "Used" AND "ExpiresAt" > t;
    END IF;

    -- Sessions: nothing can still authenticate by refresh, session record or pending two-factor challenge.
    IF EXISTS (SELECT 1 FROM auth."RefreshTokens" r WHERE NOT r."Invalidated" AND r."ExpiredAt" > t)
       OR EXISTS (SELECT 1 FROM auth."Sessions" s WHERE s."RevokedAt" IS NULL AND s."ExpiresAt" > t)
       OR EXISTS (SELECT 1 FROM auth."TwoFactorChallenges" c WHERE NOT c."Used" AND c."ExpiresAt" > t) THEN
        RAISE EXCEPTION 'legacy lock reconciliation: live refresh tokens, sessions or two-factor challenges remain; invalidate every session first.'
            USING ERRCODE = 'object_not_in_prerequisite_state';
    END IF;

    -- Independently confirm that at least one operator can sign in at cutover.
    IF NOT EXISTS (
        SELECT 1 FROM auth."UserRoles" ur
        JOIN auth."Roles" r ON r."Id" = ur."RoleId" AND r."Scope" = 'Platform' AND r."GrantsAllPermissions"
        JOIN auth."Users" u ON u."Id" = ur."UserId" AND u."EmailConfirmed" AND u."InvitedAt" IS NULL
        WHERE NOT u."LockoutEnabled" OR u."LockoutEnd" IS NULL OR u."LockoutEnd" < t
    ) THEN
        RAISE EXCEPTION 'legacy lock reconciliation: the administrative decisions would leave no eligible platform operator.'
            USING ERRCODE = 'check_violation';
    END IF;

    -- Import: a fresh receipt per administrative lock, stamped with the import time.
    UPDATE legacy_lock_plan SET lock_id = pg_catalog.gen_random_uuid() WHERE outcome = 'import';
    INSERT INTO audit."AuditEvents" ("Id", "UserId", "Action", "TargetEntityType", "TargetEntityId", "Metadata", "CreatedAt")
    SELECT p.lock_id, NULL, 'AdminLockUser', 'User', p.user_id,
           pg_catalog.jsonb_build_object('source', marker, 'lockoutEnd', p.lockout_end::text), t
    FROM legacy_lock_plan p WHERE p.outcome = 'import';
    INSERT INTO auth."AdministrativeLocks" ("UserId", "LockId")
    SELECT p.user_id, p.lock_id FROM legacy_lock_plan p WHERE p.outcome = 'import';

    INSERT INTO auth."OwnershipRevocations" ("UserId", "LockId")
    SELECT p.user_id, p.lock_id FROM legacy_lock_plan p WHERE p.outcome = 'import';

    -- Verify exact pairs on both import and replay. Never repair a missing marker silently.
    IF (SELECT count(*) FROM auth."AdministrativeLocks") <> admin_count
       OR (SELECT count(*) FROM auth."OwnershipRevocations") <> admin_count
       OR (SELECT count(*) FROM legacy_lock_plan p
           JOIN auth."AdministrativeLocks" l ON l."UserId" = p.user_id AND l."LockId" = p.lock_id
           JOIN auth."OwnershipRevocations" r ON r."UserId" = l."UserId" AND r."LockId" = l."LockId"
           WHERE p.decision = 'administrative') <> admin_count THEN
        RAISE EXCEPTION 'legacy lock reconciliation: post-check failed.' USING ERRCODE = 'internal_error';
    END IF;
END
$$;

SELECT user_id, lockout_end, decision, outcome, lock_id FROM legacy_lock_plan ORDER BY user_id;

\if :apply
DO $$ BEGIN PERFORM pg_temp.legacy_lock_check_clients(); END $$;
COMMIT;
\echo legacy lock reconciliation: applied
\else
ROLLBACK;
\echo legacy lock reconciliation: dry run, rolled back
\endif
