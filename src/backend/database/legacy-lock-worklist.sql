-- Legacy lock worklist, version 1. Read-only companion of legacy-lock-reconciliation.sql.
--
-- Lists every login that is locked now (auth."Users"."LockoutEnd" at or after the transaction time, whatever
-- "LockoutEnabled" holds) as CSV with an empty decision column for the operator to fill in:
--
--     psql -X -q -v ON_ERROR_STOP=1 -f legacy-lock-worklist.sql > decisions.csv
--
-- Output holds only user IDs and lockout ends, in UTC with full precision, so the reconciliation can match them
-- exactly. Look accounts up by ID through the usual channels. Nothing here infers a decision.

\set ON_ERROR_STOP on
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog, pg_temp;
SET LOCAL TimeZone = 'UTC';
SET LOCAL DateStyle = 'ISO, YMD';
-- Fail if a row security policy would silently hide records from this offline check.
SET LOCAL row_security = off;

COPY (
    SELECT u."Id" AS user_id, u."LockoutEnd"::text AS lockout_end, NULL::text AS decision
    FROM auth."Users" u
    WHERE u."LockoutEnd" >= transaction_timestamp()
    ORDER BY u."Id"
) TO STDOUT WITH (FORMAT csv, HEADER true);

COMMIT;
