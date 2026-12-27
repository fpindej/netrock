# Enable multiple workspaces

Both modes require workspace membership on every workspace route. One workspace is the default.

## Start a new database in multiple-workspace mode

For local Aspire, choose **Multiple workspaces** when init asks, or pass `--multitenancy` (PowerShell `-Multitenancy`). Init writes the setting to the AppHost settings of the generated project, so a later normal launch from any shell uses it, including after `--no-aspire`:

```json
"DatabasePreparation": { "InitializeMultipleWorkspaces": true }
```

The AppHost passes it to database preparation on every launch. In a project initialized with a single workspace, add the same line to `src/backend/MyProject.AppHost/appsettings.json` before the first launch on a new, empty database. Substitute the initialized project name. If init already launched Aspire and prepared a single workspace, use the [offline transition](#change-an-existing-installation) instead. Outside Aspire, set `DatabasePreparation__InitializeMultipleWorkspaces=true` for the first preparation run with the database owner login. An environment variable also overrides the AppHost settings.

Preparation still creates just one pending workspace. [Nominate its first owner](multitenancy.md#deployment-status) and accept on Home. Afterward the operator can create more workspaces. The choice persists when the variable is removed. Setting it on an existing single-workspace installation fails preparation and leaves the mode unchanged. Preparation can already have applied schema migrations before detecting a conflicting option. Keep the application offline, clear the option (the environment variable or the AppHost setting) and rerun preparation before continuing. It cannot replace a legacy cutover.

Fresh opt-in writes an `AdminEnableMultipleWorkspaces` receipt in the installation transaction with the default workspace ID, source `database-preparation v1`, database login and platform scope. An offline inventory recognizes this receipt and reports `already_enabled`.

## Change an existing installation

Use the [offline transition](../src/backend/database/enable-multiple-workspaces.sql) when the installation needs more than one workspace. Stop all replicas and verify a restorable backup before applying it. The [workspace cutover](workspace-cutover.md) from v2.6.3 always selects one workspace first.

Use a dedicated owner login. The PostgreSQL administrator used by local Aspire cannot run this transition. To try the feature locally, use a separate fresh project with its own volumes and the option above. Keep existing databases intact.

- New accounts no longer receive an automatic membership. Owners invite them.
- Platform operators can create further workspaces and nominate their first owners in the application.
- Each workspace gets its own assistant ceiling. See [assistant budgets](#assistant-budgets).

The transition is one way. No build, setting or script switches back. Rollback is a restore.

Changing mode revokes sessions and outstanding sign-in challenges. It creates no workspace, membership, role, offer or invitation. Existing memberships, owners, suspensions, roles and offers keep their current state.

## Before you start

- The default workspace is `Active`, which means its first owner accepted. A `Pending` or `Suspended` workspace is refused.
- The default workspace has at least one recoverable owner: an unsuspended owner membership whose account has a confirmed email, no pending invitation, no administrative lock, an approval matching its latest ownership revocation, and a password or external login. Resolve ownership in the application first if this fails.
- At least one confirmed platform operator has password sign-in, no pending invitation and no administrative lock. Resolve [operator recovery](offline-operator-recovery.md) first if necessary. Only an operator can provision further workspaces.
- No directory rows exist for any workspace other than the default. One-workspace mode hides such rows, so enabling would expose them. The script refuses and asks you to investigate.
- No support grant is still running. Grants last 15 minutes, so wait for them to expire. The script closes grants that are past their deadline but still open.
- Legacy assistant history is converted before the first owner accepts. [LegacyAssistantHistoryConversion](../src/backend/MyProject.Infrastructure/Features/Assistant/Conversion/LegacyAssistantHistoryConversion.cs) needs one-workspace mode and a pending workspace without an owner, so it can no longer run by the time this transition is possible. The plan prints the legacy conversations that remain unconverted. They stay in the legacy table.
- Set the [assistant budget settings](#assistant-budgets) for every replica of the new build.
- Stop every API and worker instance, scheduled job and admin tool, and block new connections, for example in `pg_hba.conf`. The script refuses other clients before the changes and again just before `COMMIT`. Without `pg_read_all_stats`, the owner cannot see other logins' session types and treats them as clients. It takes every lock with `NOWAIT`, so a remaining writer stops the run.
- Drain the job queue, including delayed retries. The script refuses while the job store holds enqueued, processing, scheduled or awaiting jobs.
- Record the decision and the confirmed default workspace ID in a change ticket.
- Repeat the [database privilege review](before-you-ship.md#database-preparation), including owner defaults and cluster-wide roles. Do not grant a reporting or backup login direct access to workspace tables.
- Take and verify a [full backup under forced row security](before-you-ship.md#backups) immediately before apply.
- Connect directly (no pooler) as the owner of the application tables, as for preparation and the cutover. Sign in as the dedicated owner login. Preparation rejects delegated role membership. Superusers, roles that bypass row security and the runtime login are refused. PostgreSQL 18 is the verified target.

### Assistant budgets

The default ceiling per workspace changes from the deployment total to half that total, rounded up. Existing usage still counts until midnight UTC, so a switch during the day can exhaust the new allowance immediately. Set `Assistant__WorkspaceDailyLimit` to choose a different maximum. In multiple-workspace mode, shared billing for tiered models also needs `Assistant__AllowSharedTieredModels=true`. Keep both settings consistent across replicas. See [before you ship](before-you-ship.md).

## Steps

1. Take the inventory. It prints the stored default workspace, the recoverable owners, the eligible operators, the rows that stay unchanged and the `inventory` fingerprint. Then it rolls back. The output contains account and workspace IDs. Keep it with the restricted change record.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -f src/backend/database/enable-multiple-workspaces.sql
    ```

2. Confirm out of band that the printed `default_workspace` is the workspace your users work in today, and that the listed owners and operators are correct. Stop if anything is wrong.
3. Dry run with the decisions. It runs every write and the post-check, then rolls back. Set `WORKSPACE_ID`, `TICKET`, `STAFF_HANDLE` and `INVENTORY` from the review. `incident` and `actor` take letters, digits and `. _ : # / -`, at most 64 characters. Never use an email, a name or a secret.

    ```bash
    psql -X -q -v ON_ERROR_STOP=1 -v default_workspace="$WORKSPACE_ID" \
        -v incident="$TICKET" -v actor="$STAFF_HANDLE" -v inventory="$INVENTORY" \
        -f src/backend/database/enable-multiple-workspaces.sql
    ```

4. Take the backup, then apply with the same arguments plus `-v apply=on`. If anything in the inventory changed since review, apply refuses and prints the new fingerprint. Review the difference and start again from step 2.
5. Repeat the dry run. It must report `already_enabled`.
6. Start a build that supports multiple workspaces, and tell users to sign in again and choose their workspace. Verify the existing owner still has access and a new account starts without a workspace.

## What it writes

Everything commits in one serializable transaction.

- **Installation.** `Multiple` becomes `true`. `DefaultWorkspaceId` stays the same.
- **Credentials.** Every live refresh token, session and two-factor challenge is revoked, and every pending assistant action approval expires. Existing clients must sign in again and select a workspace explicitly. Access tokens fail at once, because every request checks its session. Security stamps are not rotated, so pending password reset and email verification links stay valid.
- **Support grants.** An open grant past its deadline is closed as `Expired` without an actor, with the `ExpireWorkspaceSupport` receipt the application writes (`tenantId`, `grantId`, `authorityScope`). An unexpired grant is refused, because no offline actor can end it.
- **Receipt.** One platform audit event, `AdminEnableMultipleWorkspaces`, with no actor account and no target. The public audit log shows only the event. The stored receipt holds `tenantId` (the default workspace), `source` (`enable-multiple-workspaces v1`), `incident`, `actor`, `databaseLogin`, `databaseRole`, the `inventory` fingerprint, `closedSupportGrants`, `revokedCredentials`, `expiredActionApprovals` and `authorityScope` (`platform`).

Nothing else changes. Accounts, passwords, security stamps, two-factor settings, external logins, global roles, administrative locks, ownership revocations, the default workspace with its memberships, roles, assignments, offers, invitations and workspace audit, assistant conversations, keys and usage, files and jobs are retained unchanged. The script writes no workspace directory table, and the inventory fingerprint binds the whole directory to the reviewed state.

### Row security

The owner needs an unfiltered read to check rows of every workspace. As in the cutover, the script lifts `FORCE ROW LEVEL SECURITY` only during its read-only checks, while it holds `ACCESS EXCLUSIVE` locks on those tables. It forces row security again before the first write, so the support grant closure runs under its production policy. Before `COMMIT`, it checks the row security flags and every policy definition against the state at the start. Any failure rolls back everything, so no other session ever sees an unforced table. The runtime login can read the installation record but never change it.

## What it refuses

Any failure rolls back the transaction and exits with a nonzero status.

| Refused | Why |
|---|---|
| `apply` other than `on` or `off`, or apply without `default_workspace`, `incident`, `actor` and `inventory` | Apply needs every reviewed decision |
| A malformed workspace ID, reference or fingerprint, or more than one workspace ID | Invalid input |
| A `default_workspace` that differs from the stored default | The confirmation must match the installation |
| An inventory that differs from the current one | The decisions no longer match the state |
| No installation record | Run the workspace cutover first |
| `Multiple = true` without a matching preparation or transition receipt | Unexpected state. Restore the pre-transition backup or investigate |
| Rows for a workspace other than the default | Enabling would expose them. Investigate first |
| A default workspace that is `Pending`, `Suspended` or missing | The first owner must accept, or an operator must resume it |
| No recoverable owner who can sign in | Nobody could govern the default workspace |
| No eligible platform operator | Nobody could provision or recover workspaces |
| An unexpired open support grant | Wait until it expires |
| Queued, running or delayed jobs | Drain the job queue |
| Missing forced row security | Run database preparation first |
| A superuser, a role that bypasses row security, the runtime login or a role that does not own every table | The policies must bind the run |
| Other or unidentified clients, before the changes or just before `COMMIT`, or a lock held by another session | Stop every client first |

## Repeating it

After a successful apply, the same command reports `already_enabled` and changes nothing, even with `apply=on`. It does not revoke sessions opened after the transition. A repeat with a different `default_workspace` is refused.

## Rollback

- **The script fails.** Nothing was committed. Fix the cause and repeat from the inventory.
- **After apply, before the new build serves traffic.** Restore the backup taken just before apply to a new database, verify it, then switch to it. Do not set `Multiple` back by hand. The receipt, the closed grants and the revocations form one record, and the restored database still holds the revoked sessions as they were.
- **After the new build has served traffic.** Keep the installation offline. New workspaces, invitations and memberships may exist, and restoring would lose them. Reconcile new writes before any restore. See the [upgrade and release gate](tenant-boundaries.md#upgrade-and-release-gate).

## Verification

While `.claude/skills/init-verify/` exists (template repository only), `.claude/skills/init-verify/scripts/multiple-workspaces-verify.sh` runs this file against a disposable PostgreSQL 18 container. The container has the upgraded schema, the populated upgrade fixture, a non-superuser owner with every workspace row security installer applied, and a restricted runtime login. It applies the workspace cutover, then sets up the first owner's acceptance directly in SQL: an `Active` workspace, one owner and the offer consumed. It also adds live sessions, a refresh token, a two-factor challenge, an action approval and an overdue open support grant. Every run is as the owner, except the refusal cases for the superuser and runtime logins. The script checks the following:

- The inventory and dry run change nothing and list the owners, operators, closures and revocations.
- Every refusal above except the apply marker and the commit-time client recheck is exercised, and each leaves data, row security flags and policies unchanged. This includes a suspended, revoked or locked sole owner, a membership changed after review and a failure injected in the write phase, after the revocations.
- Apply changes exactly the expected tables: the installation, the support grants, audit events, refresh tokens, sessions, two-factor challenges and action approvals.
- After apply, the runtime verification files still pass. The runtime login reads `Multiple = true` and the same memberships, and cannot change the installation record.
- A clean repeat changes nothing, not even a session opened after the transition.

The refusal matrix has the following limits.

- The base is built by hand (ownership transfer, grants, the row security files), not by `--prepare-database`.
- The first owner's acceptance is simulated in SQL, not run through the application.
- The job table is a stub with only the `statename` column.
- It does not start an API, so it does not exercise explicit selection, the ambiguous route errors or the assistant budget settings.
- The rehearsal checks that an owner dump fails and that an administrator backup restores the same per-table counts and contents, policies, forced flags, inventory fingerprint and runtime access.
- It does not exercise the refusal of a table owned by another role or the commit-time client recheck.
