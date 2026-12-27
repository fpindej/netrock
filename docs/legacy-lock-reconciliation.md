# Legacy lock reconciliation

In v2.6.3, automatic sign-in throttling and administrative locks share the same expiry field. A timestamp alone cannot tell you which happened. During an offline upgrade, review every active lockout with the operator responsible for the account. Each confirmed administrative lock gets its own audit receipt in the new schema.

## Before you start

- The schema upgrade that adds `auth."AdministrativeLocks"` and `auth."OwnershipRevocations"` is applied. Both tables start empty. Complete this step before assigning workspace owners.
- Stop the application and all jobs, then disconnect every other database client. Without `pg_read_all_stats`, the script treats hidden connections as clients. Retry after background workers disconnect. Remove temporary statistics grants before database preparation.
- Before exporting, wait for the longer of the configured access token lifetime and automatic lockout interval, including any clock skew allowance. Verify that at least one confirmed platform operator without a pending invitation can sign in once the maintenance window ends.
- Keep the original pre-upgrade backup and take a second backup before reconciliation.
- You connect directly (no pooler) as the owner of the `auth` and `audit` tables. The SQL needs PostgreSQL 16 or later and has been verified on PostgreSQL 18 only.

## Steps

1. List the locked logins. Keep the file private. The export contains user IDs and UTC expiry times at full precision. Keep the header even when there are no active lockouts. Use a text editor that preserves timestamps and UTF-8 without a byte order mark.

    ```bash
    umask 077
    psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/legacy-lock-worklist.sql > decisions.csv
    ```

2. Fill in the `decision` column of every row with exactly `administrative` or `temporary`. Look each account up by its ID. Leave `user_id` and `lockout_end` unchanged so the script can detect stale decisions.
    - Use `administrative` when an administrator locked this login. The script records the lock with a fresh receipt. Only valid while `LockoutEnabled` is true for the account.
    - Use `temporary` only for an inactive timestamp on a login with lockout disabled after confirming no administrative lock is intended. If an automatic throttle is still effective, wait for expiry, export again and review the new file. Do not recategorize a throttle to get past the check. Review inactive timestamps before ever enabling lockout for those accounts. A future date would immediately block sign-in.

    The worklist lists every login whose lockout end is now or later, including accounts with lockout disabled. Stop if the cause is uncertain. Store `decisions.csv` with the restricted maintenance record and keep it out of version control.

3. Review the dry run. The commands below opt in to signing everyone out by revoking live sessions, refresh tokens and unused two-factor challenges in the same transaction. Omit `-v revoke_sessions=on` if credentials were already invalidated. In that case any live credential stops the import. It prints the plan (`import`, `present` or `none` per login) and rolls back.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v revoke_sessions=on -f src/backend/database/legacy-lock-reconciliation.sql < decisions.csv
    ```

4. Apply with the same file.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v revoke_sessions=on -v apply=on -f src/backend/database/legacy-lock-reconciliation.sql < decisions.csv
    ```

5. Repeat the dry run without `revoke_sessions` and verify that each imported lock is now `present`. If a listed timestamp passes during review, export a fresh worklist, verify the difference and repeat the dry run. Expiry alone requires no restore. Keep the application offline until all upgrade checks pass. If committed data differs from the approved plan, investigate and restore the maintenance backup before retrying.

## What the script rejects

Both scripts stop if row security would filter the results. Reconciliation runs in one serializable transaction that also holds write locks on the tables it reads. Any failure rolls back everything and exits non-zero with a message naming the user IDs or input data rows involved.

| Rejected | Why |
|---|---|
| Empty, unknown or misspelled decision, unparsable ID or time, wrong header | Incomplete or invalid input |
| `temporary` on a login with lockout enabled | Wait for the throttle to expire and export again. A mislabeled administrative lock could otherwise count as a usable replacement operator. |
| Two rows for one login | Duplicate decision |
| A locked login without a row | Incomplete decision set |
| Unknown account, different lockout end, or a lock that has expired | Regenerate the worklist and review the stale decision again |
| `administrative` where lockout is disabled | The legacy account settings contradict the decision |
| Existing rows in either incident table that are not exactly this file's earlier imports, or receipts of an earlier run without their rows | Drift since the last run |
| Administrative decisions that would leave no eligible platform operator after the upgrade | At least one confirmed platform operator without a pending invitation must have no effective lockout, even a temporary one |
| Live credentials without explicit revocation, other connected clients, an unexpected table shape, or an option other than `on` or `off` | Preconditions |

If no eligible platform operator exists before the run, keep the application offline. Resolve operator recovery first and then repeat the worklist and dry run.

## Repeating it

Running it again with the same file, after a successful apply and before anything else changes, reports every administrative login as `present` and changes nothing. Once the application has run, discard the old worklist. An unlock, a new lock or a timestamp passing makes it stale.

## What it writes

For each `administrative` decision, one `audit."AuditEvents"` row, one `auth."AdministrativeLocks"` row and one `auth."OwnershipRevocations"` row. Both incident rows use the event ID as `LockId`. The ownership revocation survives unlock. The event has action `AdminLockUser`, target type `User`, the login as target, no actor, the import time as `CreatedAt` (not the unknown original lock time), and metadata `{"source": "legacy-lock-reconciliation v1", "lockoutEnd": "<observed lockout end>"}`. Only `revoke_sessions=on` changes existing rows. It sets `RefreshTokens.Invalidated`, `Sessions.RevokedAt` and `TwoFactorChallenges.Used` on live credentials. A failure during import rolls these updates back too.

## Verification

While `.claude/skills/init-verify/` exists (template repository only), `.claude/skills/init-verify/scripts/legacy-lock-verify.sh` runs these files against a disposable PostgreSQL 18 container loaded with the upgraded v2.6.3 schema and fixture. It covers the worklist, dry run, apply, clean repeat and every rejection above, and checks that each rejected run leaves the database unchanged.
