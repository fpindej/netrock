# Workspace cutover

**For disposable upgrade rehearsals only.** This branch refuses to start on an activated database. The [cutover script](../src/backend/database/workspace-cutover.sql) rejects apply outside the disposable fixture. Never add the fixture marker to a real installation. Keep production on its current release until a compatible runtime and upgrade procedure ship together.

This rehearsal upgrades a populated v2.6.3 installation to one pending workspace. The installation has `Multiple = false`. Verified accounts without pending invitations receive non-owner memberships and eligible local role assignments, except platform operators. An operator can join only through an independent invitation. Ownership starts when the designated first owner accepts the offer. Startup never applies the cutover.

## Before you start

- Review copied role names. Rename names containing non-ASCII characters, including Czech diacritics, in the source application if needed. The SQL rejects names it cannot normalize exactly.

- [Owner transfer](owner-transfer.md), if needed, then [database preparation](before-you-ship.md#database-preparation) and [legacy lock reconciliation](legacy-lock-reconciliation.md) are complete. Preparation must have installed forced workspace row security. The script refuses without it.
- Stop every API and worker instance, scheduled job and admin tool, and block new connections, for example in `pg_hba.conf`. The script refuses other clients before the changes and again just before `COMMIT`. Without `pg_read_all_stats`, the owner cannot see other logins' session types and treats them as clients. It takes every lock with `NOWAIT`, so a remaining writer stops the run. A background worker hidden from the owner may also stop it. Verify the database is idle and retry.
- Drain the job queue, including delayed retries. The script refuses while the job store holds enqueued, processing, scheduled or awaiting jobs.
- At least one confirmed platform operator must have password sign-in, no pending invitation and no administrative lock. Reissuing an offer needs recent local authentication. Only an operator can reissue an expired offer, and a repeat run changes nothing. Resolve [operator recovery](offline-operator-recovery.md) first if necessary.
- Agree on the first owner with the deployment owner, out of band. The nominee needs a confirmed email, no pending invitation, no administrative lock, a password or external login, and must not be a platform operator. Record the decision in a change ticket.
- Take a backup with `pg_dump -Fc` immediately before apply and verify that it restores. Keep the pre-upgrade backup too.
- Connect directly (no pooler) as the owner of the application tables, as for preparation. Use the same login for every run. If the owner has `NOLOGIN`, connect as an authorized maintenance login and put `-c 'SET ROLE app_owner'` before `-f` in each command. Superusers and roles that bypass row security are refused, so the production policies check every write. PostgreSQL 18 is the verified target.

## Rehearsal steps

1. Take the inventory. It prints how each account and role would be treated and the `inventory` fingerprint. Then it rolls back. The output includes account IDs, role names, permissions and assignments. Keep it with the restricted change record.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/workspace-cutover.sql
    ```

2. Review every `account` and `role` row against [what it writes](#what-it-writes), especially the excluded operators, the excluded unverified accounts, dropped grants and each `global_grant_review` entry. Stop if any treatment is wrong. Fix the source data in the old application before the maintenance window, then take a new inventory.
3. Dry run with the decisions. It runs every write and the post-check, then rolls back. Set `NAME`, `OWNER_ID`, `TICKET`, `STAFF_HANDLE` and `INVENTORY` from the review. `incident` and `actor` take letters, digits and `. _ : # / -`, at most 64 characters. Never use an email, a name or a secret.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v workspace_name="$NAME" -v first_owner="$OWNER_ID" \
        -v incident="$TICKET" -v actor="$STAFF_HANDLE" -v inventory="$INVENTORY" \
        -f src/backend/database/workspace-cutover.sql
    ```

4. Take the backup, then apply with the same arguments plus `-v apply=on`. If the source inventory or the workspace permission allowlist changed since review, apply refuses and prints the new fingerprint. Review the difference and start again from step 2.
5. Repeat the dry run. It must report `already_cut_over`.
6. Verify that legacy startup refuses the installation. Exercise acceptance with the restricted runtime probe. Only the nominated account can accept the offer, which expires after 72 hours. Reissue requires an eligible operator and the exact previous offer ID.

## What it writes

Everything commits in one serializable transaction.

| Account state | Treatment |
|---|---|
| Holds a platform-scope role that grants all permissions | `operator`: no membership and no copied grant. Platform authority grants no workspace access. An owner can invite the account later. |
| Confirmed email and no pending invitation, including an account under an administrative lock | `member`: an unsuspended non-owner membership. The lock stays account-wide and admission already refuses it. After unlock, the membership works. |
| Unconfirmed email or a pending legacy invitation | `excluded_unverified` receives no membership or copied grant. After verification, an owner must invite the account and select the intended role. |

- **Roles.** Each tenant-scope role that stores at least one workspace-grantable permission (`roles.view`, `assistant.use`, `assistant.history`, `assistant.personal_keys`, `assistant.premium` or `assistant.restricted`) is copied at rank 0, keeping its name, with only those permissions. The plan lists every dropped grant, such as `users.manage`. Roles with no grantable permission and every platform role are not copied. Each membership is assigned the copies of the roles its account holds. The source global roles and their assignments stay intact. Review each legacy holder of global permissions such as `users.manage` before activation. A grant omitted from a workspace copy can still have installation-wide effects in legacy code. Never enable multiple workspaces with those paths active.
- **Offer.** One `FirstOwner` offer to the nominee expires 72 hours after apply. It expects the nominee's latest ownership revocation, or none. It shares its ID with an `AdminCreateWorkspace` platform audit event that has no actor account. The event targets the nominee. Its metadata holds the `tenantId`, `source` (`workspace-cutover v2`), `incident`, `actor`, `databaseLogin`, `databaseRole`, the `inventory` fingerprint, membership, role and assignment counts, `revokedCredentials` and `authorityScope` (`platform`). The audit APIs omit this metadata.
- **Credentials.** The script revokes live refresh tokens, sessions and two-factor challenges and expires outstanding assistant action approvals. The security and concurrency stamps of every account with a password or external login are rotated. Everyone signs in again. A new stamp also voids that account's pending password reset and email verification links. The plan counts them as `voided_email_links`, and those users request new links. An account without a password or external login holds no credential, so it keeps its stamp and its pending invitation link. After completing the account invitation, it still needs a new workspace invitation.

It never deletes or rewrites other data. Accounts, passwords, two-factor settings, external logins, global roles, administrative locks, ownership revocations, audit history, assistant conversations, keys and usage, files and jobs are retained unchanged. Assistant history is not migrated to the workspace. It creates no workspace audit event, because one needs an actor membership.

### Row security

The owner needs an unfiltered read to check for existing rows. The script lifts `FORCE ROW LEVEL SECURITY` only during its read-only checks, while it holds `ACCESS EXCLUSIVE` locks on those tables. It forces row security again before the first write. All writes run under the production policies, bound to the new workspace. Before `COMMIT`, it checks the row security flags and every policy definition against the state at the start. Any failure rolls back everything, so no other session ever sees an unforced table.

## What it refuses

Any failure rolls back the transaction and exits with a nonzero status.

| Refused | Why |
|---|---|
| `apply` other than `on` or `off`, or apply without `workspace_name`, `first_owner`, `incident`, `actor` and `inventory` | Apply needs every reviewed decision |
| A malformed name, user ID, reference or fingerprint, or more than one first owner | Invalid input |
| An inventory that differs from the current one | The decisions no longer match the state |
| An unknown, unconfirmed, invited, locked or operator nominee, or one who cannot sign in | Only a verified account can be offered ownership |
| A copied role whose name is not printable ASCII of at most 64 characters, or two copies with the same name | Rename the role first. This keeps the stored name identical to what the application would normalize |
| An effective lockout without an administrative lock | Finish legacy lock reconciliation |
| Queued, running or delayed jobs | Drain the job queue |
| A first owner named while no platform operator is confirmed, free of a pending invitation and unlocked | Nobody could reissue an expired offer |
| An installation record this file did not write, or workspace, invitation or workspace audit rows without one | Unexpected state. Restore the pre-cutover backup or investigate |
| Missing forced row security | Run database preparation first |
| A superuser, a role that bypasses row security or a role that does not own every table | The policies must bind the run |
| Other or unidentified clients, before the changes or just before `COMMIT`, or a lock held by another session | Stop every client first |

## Repeating it

After a successful apply, the same command reports `already_cut_over` and changes nothing, even with `apply=on`. It does not check whether the offer was accepted since.

## Rollback

- **The script fails.** Nothing was committed. Fix the cause and repeat from the inventory.
- **After apply, before the workspace release serves traffic.** Restore the backup taken just before apply to a new database, verify it, then switch to it. Every API build of this release refuses to start on a cut-over database. Older builds such as v2.6.3 have no such check, so keep them stopped and their connection strings removed. Then nothing writes in between. Do not delete the cutover rows by hand. The offer, its audit receipt and the revocations form one record.
- **After the workspace release has served traffic.** Keep the installation offline and follow the release recovery instructions. New writes must be reconciled before any restore. See the [upgrade and release gate](tenant-boundaries.md#upgrade-and-release-gate).

## Verification

While `.claude/skills/init-verify/` exists (template repository only), `.claude/skills/init-verify/scripts/workspace-cutover-verify.sh` runs this file against a disposable PostgreSQL 18 container. The container has the upgraded schema, the populated upgrade fixture, a reconciled administrative lock, a non-superuser owner with all workspace row security installers applied, and a restricted runtime login. Every run is as the owner. The script checks the following:

- The SQL allowlist matches `RolePermissionPolicy.WorkspaceGrants`.
- The inventory and dry run change nothing.
- Every refusal above leaves data, row security flags and policies unchanged. This includes a failure injected in the write phase, after the revocations.
- Apply changes exactly the expected tables.
- After apply, the runtime verification files still pass, unscoped runtime reads see no rows and the nominee's account scope sees the offer.
- After apply, the startup check of this release refuses the database.
- A clean repeat changes nothing.
- A nominee with an earlier lifted incident gets an offer bound to that receipt.

The refusal matrix has the following limits.

- The base is built by hand (ownership transfer, grants, the row security files), not by `--prepare-database`.
- The job table is a stub with only the `statename` column. The state names follow the Hangfire PostgreSQL store.
- The startup refusal is checked as the predicate `RuntimeDatabaseVerifier` evaluates, not by starting an API.
- It does not exercise `SET ROLE` from a maintenance login, the refusal of a table owned by another role, the commit-time client recheck, or a full HTTP sign-in.

The separate [upgrade rehearsal](../.claude/skills/init-verify/scripts/upgrade-verify.sh) runs the real owner command on an isolated restore, enables Hangfire, applies the script, checks the legacy initializer refusal and exercises the operator directory and recipient services. The probe creates synthetic fresh sessions in that disposable database. It checks the operator has no implicit membership, the first offer can be accepted only once and a workspace receipt exists.
