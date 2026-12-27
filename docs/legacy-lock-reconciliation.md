# Legacy lock reconciliation

In v2.6.3, automatic sign-in throttling and administrative locks share the same expiry field. A timestamp alone cannot tell you which happened. During an offline upgrade, review every active lockout with the operator responsible for the account. Each confirmed administrative lock gets its own audit receipt in the new schema.

## Before you start

- The schema upgrade that adds `auth."AdministrativeLocks"` is applied and the table is empty.
- Stop the application and all jobs, then disconnect every other database client. Without `pg_read_all_stats` it cannot see what another login's session is, so it counts that connection as a client. Retry after background workers disconnect.
- Invalidate every session before running the import. The script refuses to run with active refresh tokens, unrevoked live sessions or outstanding two-factor challenges. It leaves them unchanged. Keep the application stopped for at least the access token lifetime so issued access tokens have expired too.
- Keep the original pre-upgrade backup and take a second backup before reconciliation.
- You connect directly (no pooler) as the owner of the `auth` and `audit` tables. The SQL needs PostgreSQL 16 or later and has been verified on PostgreSQL 18 only.

## Steps

1. List the locked logins. Keep the file private. The export contains user IDs and UTC expiry times at full precision. Keep the header even when there are no active lockouts.

    ```bash
    umask 077
    psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/legacy-lock-worklist.sql > decisions.csv
    ```

2. Fill in the `decision` column of every row with exactly `administrative` or `temporary`. Look each account up by its ID. Leave `user_id` and `lockout_end` unchanged so the script can detect stale decisions.
    - Use `administrative` when an administrator locked this login. The script records the lock with a fresh receipt. Only valid while `LockoutEnabled` is true for the account.
    - Use `temporary` only for confirmed automatic throttling. Nothing is recorded and the lockout ends at its `lockout_end` as before.

    The worklist lists every login whose lockout end is now or later, including accounts with lockout disabled. Stop if the cause is uncertain. Store `decisions.csv` with the restricted maintenance record and keep it out of version control.

3. Review the dry run. It prints the plan (`import`, `present` or `none` per login) and rolls back.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/legacy-lock-reconciliation.sql < decisions.csv
    ```

4. Apply with the same file.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v apply=on -f src/backend/database/legacy-lock-reconciliation.sql < decisions.csv
    ```

5. Repeat the dry run and verify that each imported lock is now `present`. Keep the application offline until all upgrade checks pass. On an unexpected result, stop and restore the maintenance backup before retrying.

## What the script rejects

Both scripts stop if row security would filter the results. Reconciliation runs in one serializable transaction that also holds write locks on the tables it reads. Any failure rolls back everything and exits non-zero with a message naming the user IDs or input data rows involved.

| Rejected | Why |
|---|---|
| Empty, unknown or misspelled decision, unparsable ID or time, wrong header | Incomplete or invalid input |
| Two rows for one login | Duplicate decision |
| A locked login without a row | Incomplete decision set |
| Unknown account, different lockout end, or a lock that has expired | Regenerate the worklist and review the stale decision again |
| `administrative` where lockout is disabled | The legacy account settings contradict the decision |
| Existing rows in `auth."AdministrativeLocks"` that are not exactly this file's earlier imports, or receipts of an earlier run without their rows | Drift since the last run |
| Administrative decisions that would leave no eligible platform operator after the upgrade | A platform-scope, grants-all role holder with confirmed email and no pending invitation must remain outside the administrative set |
| Live sessions, other connected clients, an unexpected table shape, or `apply` other than `on` or `off` | Preconditions |

If no eligible platform operator exists before the run, keep the application offline. Resolve operator recovery first and then repeat the worklist and dry run.

## Repeating it

Running it again with the same file, after a successful apply and before anything else changes, reports every administrative login as `present` and changes nothing. Once the application has run, discard the old worklist. An unlock, a new lock or an expired throttle makes it stale.

## What it writes

For each `administrative` decision, one `audit."AuditEvents"` row and one `auth."AdministrativeLocks"` row with `"LockId"` equal to the event's `"Id"`. The event has action `AdminLockUser`, target type `User`, the login as target, no actor, the import time as `CreatedAt` (not the unknown original lock time), and metadata `{"source": "legacy-lock-reconciliation v1", "lockoutEnd": "<observed lockout end>"}`. No existing row changes.

## Verification

While `.claude/skills/init-verify/` exists (template repository only), `.claude/skills/init-verify/scripts/legacy-lock-verify.sh` runs these files against a disposable PostgreSQL 18 container loaded with the upgraded v2.6.3 schema and fixture. It covers the worklist, dry run, apply, clean repeat and every rejection above, and checks that each rejected run leaves the database unchanged.
