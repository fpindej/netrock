# Tenant isolation verification

These are required scenarios, not claims of coverage. Each release PR must identify the rows it proves and link executable tests. Keep the existing single-workspace regression suite.

## Fixtures and oracles

Use a disposable PostgreSQL 18 instance. Seed unrelated workspaces A and B with deliberately identical role names and overlapping resource labels. Give one account owner access in A and read-only access in B. Include an A-only member, a B-only member, an account without memberships, two sessions for one account, a disabled membership, a suspended tenant and a platform operator without membership. Give every workspace distinct sentinel content. Run both directions and reuse the same pooled connection. Use a new context to inspect committed state.

For each operation prove an allowed action, an absent object, and an existing but inaccessible object. Compare status, error body, counts, links, cache, database changes, messages, files, usage and mock provider calls. No distinguishing metadata or side effects outside the allowed scope. Security logs may record the denied attempt without revealing foreign content. Use explicit barriers and fake time for races.

| Boundary | Required evidence before enabling multiple workspaces |
| --- | --- |
| Authentication | Login, OAuth, 2FA, refresh and logout with zero, one and several memberships. Reuse an old token after removal, suspension, rank change, invitation acceptance and transfer. No stale authority. |
| Deployment mode | Exercise implicit selection with explicit membership in singleton mode. Revoke the member. Cut over, reject legacy routes and old tokens, remove the second workspace and verify no fallback. Fail startup on conflicting replica configuration. |
| Context | Omitted, duplicate, malformed and conflicting selections fail closed. No mutable fallback across SSR, API proxy, browser navigation or job scopes. Test simultaneous tabs, refresh races, back, deep links, replayed forms, cancelled navigation and late responses. |
| Membership | Invite an existing and a new account without disclosing registration. Bind acceptance to the verified recipient, workspace and intended role. Test expiry, double redemption, revoked inviter, changed grant and wrong account. Removal preserves the other memberships and global sign-in. |
| Administration | List, search, count, page and mutate only visible members and roles. Exercise PII permissions, repeated role names, cross-workspace role IDs and privilege changes between read, write and retry. Tenant actions cannot reset credentials or change global identity. |
| Ownership | Race transfers, demotion, removal and global account deletion across every owned tenant. Preserve a recoverable owner and the last platform operator. Exercise owner recovery without a permanent back door. |
| Administrative lock | Lock an owner of A and B where only B has a second owner. Freeze A immediately, including jobs and elevation. Race locks of both owners in B. Temporary login lockouts must not freeze either workspace. Account recovery cannot restore ownership. Verify replacement acceptance and preserve independent suspension. |
| Operator recovery | One active verified peer with a recent sign-in can recover the specific lock once. Deny self-recovery, ordinary unlock, workspace-only roles, sign-ins at or beyond 15 minutes even after refresh, and revoked sessions. Race role loss and a later lock. Roll back on audit failure. Verify one permanent record, normal sign-in with existing factors and rejection of old sessions. Rehearse offline recovery without a peer. |
| Elevation | Deny implicit platform wildcard. Check actor, session, target, reason, expiry, revocation and exit. Fail closed if durable audit cannot be written. Race elevation expiry with writes. |
| Storage | Direct IDs, joins, projections, aggregate counts, detached updates, reparenting, deletes, restore, bulk operations and direct SQL. Verify tenant-local unique keys, composite references, query plans, rollback and pooled connection reuse after cancellation. |
| Cache and jobs | Warm two replicas before revocation. Revoke a platform role, a session and a membership independently. Reject stale elevation and reads on both replicas. Test negative entries, cross-user keys, delayed work, retries, missing scope and deleted tenants. Verify actor and target during execution. No cross-tenant delivery or shared cached authority. |
| Files and audit | List, download, replace and delete by foreign ID. Exercise signed link lifetime and object prefixes. Check redaction and scope in history, logs, audit exports and notifications. The tenant equivalent of `GET /api/v1/admin/users/{id}/audit` must exclude other workspaces and account events. |
| Assistant | Distinguish shared credentials, private keys, provider grants, saved history and quotas. Reject foreign conversations and wrong-scope billing. Switch or revoke mid-stream. Test concurrent quota exhaustion with a fake provider. |
| UX | Keyboard and screen reader checks, mobile through ultrawide, all palettes, both modes, English and Czech. No flash of the prior workspace, including errors and disconnected states. |
| Upgrade | Fresh init and populated v2.6.3 migration with overlapping roles, stale sessions, pending invites, saved credentials and ambiguous ownership. Verify row counts, access deltas, interrupted upgrade, restart and restore from backup. Never silently assign authority. |

## Upgrade permission checks

The rehearsal compares the compiled permission names and scopes before and after the upgrade, including a second startup. It checks role definitions and rank rules separately. The reviewed v2.6.3 change adds `platform_operators.recover` to the platform wildcard. No stored assignment changes. Even an explicit stored grant cannot authorize recovery without current platform operator eligibility and a recent verified sign-in. Review any customized permission catalog before applying this upgrade. A different source change or an additional permission fails the rehearsal.

## Verified storage and authority checks

[Directory tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceDirectoryPostgresTests.cs) cover composite references, scoped uniqueness and grant removal. [Authority tests](../src/backend/tests/MyProject.Component.Tests/Services/WorkspaceAuthorityPostgresTests.cs) use matching role and membership IDs across workspaces. They verify scoped permissions, one scope command and one membership query per read, and rejection after suspension or removal.

[Admission tests](../src/backend/tests/MyProject.Api.Tests/Routing/Workspaces/WorkspaceAdmissionTests.cs) send signed tokens through the real pipeline to the read-only authority endpoint and test-only authorization probes. Concurrent authority requests for identically named workspaces must return the correct membership IDs and grants with caching disabled. They cover two workspaces with the same role name, membership without roles, an operator with the wildcard, inert stored grants, grant changes after token issue, suspension, revoked sessions, anonymous requests, competing selectors and non-canonical IDs. Concurrent requests using one access cookie retain separate permissions. Membership suspension blocks only the affected workspace and session revocation blocks both. An unavailable workspace or membership returns the same 404 body as an unknown route. Missing grants return 403, competing selectors return 400 and invalid sessions return 401. [Validation tests](../src/backend/tests/MyProject.Api.Tests/Routing/Workspaces/WorkspaceScopeValidationTests.cs) check route and authorization metadata in both directions.

[Peer recovery tests](../src/backend/tests/MyProject.Api.Tests/Features/PlatformOperators/PlatformOperatorRecoveryHttpTests.cs) share the restricted PostgreSQL host. They verify that a fresh sign-in after recovery grants access to ordinary memberships but cannot revive ownership. Old tokens remain invalid. [Transaction tests](../src/backend/tests/MyProject.Component.Tests/Services/PlatformOperatorRecoveryPostgresTests.cs) cover the strict sign-in age boundary, lock replacement, participants changing while blocked, two simultaneous recoveries, audit failure and lost commit acknowledgements.

The admission tests use the in-memory store by default. Set `TEST_POSTGRES_CONNECTION_STRING` through the disposable test runner to run them under the forced directory policies below. Setup verifies the application's login and confirms an unscoped query sees no rows in each populated directory table. A failed setup stops the tests. The restricted login handles account creation, token issuance and HTTP requests. An administrative connection seeds the directory, verifies committed rows and simulates changes by another writer. PostgreSQL rejects a stored wildcard, so the test uses an unknown permission there. Both paths check that a platform wildcard grants no workspace access. CI runs these tests in memory first, then requires a PostgreSQL connection for the full backend suite. This checks the application's own filtering even when database policies would hide an incorrect query. The rename HTTP test needs PostgreSQL and runs in the full suite.

### Installation mode

[Startup tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceDirectoryVerificationPostgresTests.cs) prove that only one installation record is possible, its default workspace must exist and cannot be deleted, and the runtime cannot change the mode. They reject table or column write grants, public access and row policies that could hide the selection. During staging, both recorded modes block builds that still expose legacy routes.

### Workspace writes and receipts

Send `PUT /api/v1/t/{tenantId}/name` with `name` and `expectedMembershipId` from the form's original authority response. The route selects the workspace. The membership ID only detects stale intent. After waiting for locks, [the write transaction](../src/backend/MyProject.Infrastructure/Tenancy/Directory/WorkspaceWriteTransaction.cs) checks the authenticated account, current session, stamp, membership, owner approval and workspace state again. A new membership must open a new form. A lock timeout before commit rolls back with HTTP 409 and `workspace_change_busy`. After an uncertain commit, read the current name before submitting another change.

Each actual change appends one `workspace.renamed` receipt in the same transaction. The receipt contains the workspace, event and actor membership IDs and a UTC time. It survives membership removal and contains neither the names nor a global account ID. The global activity log cannot serve these receipts. The runtime has only SELECT and INSERT on `audit."WorkspaceAuditEvents"`, and row policies allow those operations only within the bound workspace. Owner preparation installs [the policies](../src/backend/database/workspace-audit-row-security.sql). Startup runs [the grant and policy check](../src/backend/database/verify-workspace-audit.sql) immediately after the directory check.

[Role tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceRolesPostgresTests.cs) exercise owner-only operations. A held role cannot be deleted even if a policy hides assignments. A deletion request posts the original name, grants and membership to `roles/{roleId}/delete` so clients never need a DELETE body. Role receipts include a local target ID even after deletion. Stale state, duplicate names and held roles are conflicts (409).

[Rename tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceRenamePostgresTests.cs) hold real locks during demotion, revocation and suspension. They also force an audit failure, a transient retry and an unknown commit outcome. [Audit tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceAuditPostgresTests.cs) exercise rollback, foreign IDs, pooled scopes and forbidden mutations. Keep these tests under the restricted login even if an administrative connection is convenient for setup.

### Row security prototype

[Row security prototype tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceRowSecurityPostgresTests.cs) use a test-only table with a composite key under forced row security. They connect as a non-owner, non-superuser login without bypass rights and set transaction-local scope. They cover pooled connection reuse on one server process, prepared generic plans, rollback, retry, cancellation, missing or malformed scope, foreign IDs, reparenting, set-based updates and deletes, and direct SQL.

A multi-row insert with a foreign row fails as a whole. PostgreSQL also rejects binary `COPY FROM` for the restricted role even when the scope matches. Use policy-checked inserts for imports.

The negative control deliberately uses a session setting with pool resets disabled. The next checkout sees the previous workspace. Use only a transaction-local setting after verifying the caller and target. Reapply it inside each retry. The runtime login can choose a setting, so the policy protects against missing predicates but cannot authenticate membership. The six directory tables require forced row security. Verify other workspace resources, provisioning and elevation separately before activation.

### Hangfire storage under a restricted login

[Hangfire tests](../src/backend/tests/MyProject.Component.Tests/Persistence/HangfireRestrictedRolePostgresTests.cs) install the pinned Hangfire.PostgreSql schema as a non-superuser owner. A separate runtime login with `PrepareSchemaIfNecessary = false` can store, read and remove a recurring job and acquire distributed locks. PostgreSQL rejects attempts to create, alter, drop or truncate tables. A manual trigger enqueues a job. The runtime login can fetch it, remove it from the queue, mark it deleted, requeue it and fetch the same job again. No worker starts, so execution, expiration and counter aggregation still need verification.

EF, Hangfire and the job mutation lock share a connection string. The API refuses to install or upgrade job storage. Verify these deployment steps before enabling job execution.

1. Provision the `hangfire` schema for the owner before running the installer if that role lacks database `CREATE`.
2. After each install or upgrade grant the runtime login schema `USAGE`, table `SELECT, INSERT, UPDATE, DELETE` and sequence `USAGE, SELECT`. The installer does not grant these privileges.
3. Compare `SELECT max(version) FROM hangfire.schema` with the package version expected by the tests (`InstalledVersion`, currently 23) before serving traffic. With startup installation enabled, a restricted login can open a current schema but cannot apply a pending script. Degraded mode can let startup succeed with the old version. With installation disabled, a missing schema surfaces on read as `undefined_table` and on lock acquisition as a timeout.

### Directory policies under a restricted login

[Directory tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceDirectoryRowSecurityPostgresTests.cs) apply the [row security artifact](../src/backend/database/workspace-directory-row-security.sql) to the six directory tables generated from the EF model. The runtime login sets either an account ID or a workspace ID inside a transaction. Setting both or neither hides all directory rows. The account path can lock its memberships, including suspended owners, and delete only its own non-owner memberships. Assignment deletion cascades even though the account cannot read grants. Only the nominated account can see its own pending offer snapshot in account scope. It cannot change or consume an offer in that scope. A nomination alone exposes no workspace row, membership or permission. Ordinary workspace transactions cannot read or change offers. Redemption binds the exact inbox offer ID in transaction-local `app.owner_offer`, allowing a lock and deletion of that offer only. The operator nomination path binds `nominate` in the same workspace boundary. These database settings constrain queries. The application must still authorize each operation. Account deletion discards the pending offer and preserves the nomination audit.

The production directory reader and account deletion guard bind scope on every PostgreSQL attempt. The applied policies verify three cases.

- The deletion guard binds the authorized target before reading memberships in a serializable transaction. Any pre-existing scope aborts the operation. If a writer skips the guard, the account foreign key still prevents deleting an account whose memberships are invisible.
- An account listing can see owner flags and memberships across workspaces. The authority reader returns no authority in an account transaction. A caller-owned workspace transaction must match both the workspace and the EF transaction ID. An inherited workspace setting alone cannot satisfy that check.
- Standalone authority reads bind a fresh transaction, then read membership and all grants in one query. A simulated serialization failure after binding forces a fresh attempt. Tests reuse one server process with pool resets disabled to prove the binding ends with commit or rollback.

**Use a disposable database for this rehearsal.** Production rollout still requires separate owner and runtime credentials, mandatory scope checks, deployment verification and a complete rehearsal of the role split.

Apply version 1 offline after migrations. Connect as the directory table owner. For a non-login owner, select it with `SET ROLE` in the same session. Run the file outside any existing transaction. From the repository root with the owner and database already selected in the PostgreSQL client environment, run

```sh
psql -X -v ON_ERROR_STOP=1 -f src/backend/database/workspace-directory-row-security.sql
```

The installer locks all six ordinary tables with a ten-second lock timeout. It uses a fixed search path and inlines scope checks. A missing table, inheritance, wrong owner, additional permissive policy or name collision aborts the transaction. Reapplication replaces only the expected permissive policies marked with this version. Other restrictive policies remain in place for manual review and block runtime verification. A version comment identifies managed policies but cannot prove their definitions. [Installer tests](../src/backend/tests/MyProject.Component.Tests/Persistence/WorkspaceDirectoryRowSecurityArtifactPostgresTests.cs) exercise rollback, retry, reapplication and a hostile search path. The upgrade rehearsal runs the file through psql as a non-superuser owner on fresh, upgraded and restored databases.

After installation, open a fresh connection as the actual runtime login and run the [read-only directory check](../src/backend/database/verify-workspace-directory.sql). It requires direct sign-in with `NOINHERIT`, no role memberships, no elevated database privileges or schema creation rights, and data manipulation privileges on all six tables. Do not use `SET ROLE`. Keep `ON_ERROR_STOP=1` in automation. Without it, psql can return success after an error and rollback. A successful check prints `Directory verification v1 passed.`

```sh
psql -X -v ON_ERROR_STOP=1 -f src/backend/database/verify-workspace-directory.sql
```

The check also verifies the restricted assignment foreign key and unique owner offer ID. The audit check requires a nullable UUID target for role and ownership changes. The directory check refuses additional policies, including restrictive ones that can hide owners or assignments from integrity checks. It compares each managed policy's command, target roles, version, read expression and write check with the expected PostgreSQL 18 catalog output. Review views, triggers, rules, functions that run as their owner and schema changes separately. The check covers direct directory access only. Verify application workflows separately. A database upgrade that changes expression formatting requires review before rollout. The upgrade rehearsal runs the check on fresh, upgraded and restored databases.

Application startup runs this same embedded directory check before seeding. An initialized application also requires the exact migration history. When jobs are enabled it checks the job store version, required tables and runtime table and sequence privileges. Global accounts remain outside row security. The application must still protect the last owner and authorize each operation.

Forced policies also apply to later data migrations run by the owner. An unscoped update can affect zero rows. Run scoped migrations offline with explicit row-count checks, then reapply and verify the policies after any table replacement. To undo a rehearsal, discard the scratch database or restore the verified pre-install backup to an isolated instance. Do not disable row security on a serving database.
