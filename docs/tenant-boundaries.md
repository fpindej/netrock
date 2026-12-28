# Workspace boundaries

**Workspace isolation in MyProject.** See the [isolation tests](tenant-isolation-tests.md) and [upgrade from v2.6.3](workspace-cutover.md).

A workspace is a tenant. A person signs into one account and can belong to several workspaces. Treat workspace selection as part of the operation the person intended. Treat membership as a separate fact that the server verifies.

## One request, one workspace

Use an immutable workspace ID in browser routes (`/t/{tenantId}/...`) and tenant API routes (`/api/v1/t/{tenantId}/...`). For example, two tabs can show A and B. If A submits an edit after B refreshes the session, the edit must still target A. If access to A was revoked, deny it. Never replay it against B.

- Keep refresh lineage and authentication cookies independent of workspace selection. Replacing a shared cookie on switch would change the target of another tab's next request. Preserve the explicit target across SSR, the proxy and authentication retry. Reject additional selectors and ambiguous requests. Bind form actions to the rendered workspace. Never derive write targets from local storage.
- Validate the account, session and security stamp. Include a stable session ID in access tokens and keep revocation state independent of individual refresh-token rows. A single rotated token cannot establish that the session is still valid. Recheck session validity on reads and inside write transactions.
- Resolve a single scope after authentication, before authorization. Classify each operation as public, account, platform, tenant or trusted system work. Reject missing classifications in tests. Unknown or absent scope grants no tenant authority. A system job must enter a fresh explicit tenant scope for each tenant.
- Return global account details from the existing unversioned account API. Return effective workspace permissions separately. Never authorize a workspace action from an account projection, a JWT role name, a cached profile or the platform wildcard. Derive roles by ID and recompute grants on the server. Strip tenant grants from newly issued global tokens and reject old tokens at cutover.
- On a switch, cancel loads and streams, discard drafts and workspace state, and ignore late completions. Remount the workspace shell. Clear cached data on logout. The account shell may link back to a workspace but cannot issue operations on behalf of a remembered workspace.

### One-workspace installations

Fresh installations have one pending default workspace. In **Platform → Workspace directory**, a platform operator nominates a verified first owner. The nominee signs in and accepts the offer. Use a separate ordinary account for the nominee. Seeding the operator alone never activates a workspace.

Both modes use explicit `/api/v1/t/{tenantId}/…` routes and the same membership checks. Never infer scope from the number of accessible workspaces. Suspending one destination must not redirect a request into another.

The installation record stores the mode and default workspace ID. Startup requires exactly one record. [Enable multiple workspaces](enable-multiple-workspaces.md) at first preparation of a fresh database or offline after the first owner accepts. Only platform operators can provision additional workspaces. Returning to one workspace requires a restore.

### Account navigation

`GET /api/v1/account/workspaces` reads only the signed-in account's memberships in a read-only transaction. Each entry includes the workspace ID, display name and `isSingleWorkspace`. This flag describes the installation. Clients may open the sole destination automatically only when the flag is true and the authority check succeeds. A missing flag or a single membership alone leaves the choice to the user. Duplicate names are valid. Suspended memberships, inactive workspaces and the account's own revoked ownerships do not appear. A non-owner can still see their own membership destination during an ownership freeze. The directory cannot inspect other accounts' ownership, and it grants no access. Check `GET /api/v1/t/{tenantId}/authority` on every selection and direct visit. Clear prior workspace data before loading. A failed admission must lead to the account shell with an unavailable destination, never another workspace selected automatically.

## Changes clients must plan for

In v2.6.3, the account API and JWT described combined authority. Now `GET /api/users/me` lists platform roles and expanded platform permissions only. JWTs identify the account and session without role, wildcard or permission grants. Load workspace capabilities from `GET /api/v1/t/{tenantId}/authority`. Upgrade API clients before deployment.

`ValidateSessionAsync` checks the current database stamp and an unrevoked, unexpired session belonging to the account on every authenticated request. Pre-upgrade tokens without this binding require fresh authentication. At workspace cutover invalidate all earlier refresh families, rotate credentials and verify current platform and workspace grants separately. A revoked operator must never elevate from old claims.

The following six account operations return HTTP 409 if any individual database lock wait reaches five seconds before the first commit attempt. Self-deletion returns `user_delete_busy`. Administrative deletion, lock, unlock and both forms of role removal return `admin_account_change_busy`. These conflicts roll back the attempt. Show the localized message and let the caller retry. A lost commit response requires separate verification and never qualifies for this conflict.

The avatar URL remains `GET /api/users/{userId}/avatar`. Only the authenticated account can download its own image. Other IDs return the same 404 as a missing avatar, even for an operator. Clients must discard previously cached avatar responses on upgrade. New responses use `no-store`. Upload and deletion use `/api/users/me/avatar` and derive the object key from the account. No workspace file, signed URL or audit export endpoint ships in the template. For future workspace files, authorize each operation against live membership and scope both metadata and object keys to the workspace. A shared account avatar is never a workspace attachment.

Legacy tenant grants such as `users.manage` and `users.manage_2fa` confer no platform authority. Global account deletion and local membership removal are separate actions.

| Current admin operation | After cutover |
| --- | --- |
| Create account or invite | A workspace owner invites an existing verified account directly to that workspace. Wait for a new user to verify their registration or complete the platform account invitation from **Users**. An invited account can already be email-confirmed while setup is pending. Revoke and reissue any workspace invitation sent too early. |
| Lock, unlock or delete account | Separate workspace suspension, reinstatement and membership removal. Global actions require independent platform authority or an applicable self-service flow. |
| Verify email, send password reset, disable 2FA | Account recovery or a separately authorized platform process. No workspace equivalent. |
| Read user audit history | Only an owner can read workspace events. Filter by the local membership ID. Global and unrelated activity stays out. |

## Who owns what

| Owner | Records and decisions |
| --- | --- |
| Account | Authentication, verified addresses, password, OAuth links, 2FA, global profile, avatar, session lifecycle and private credentials. Workspace administrators cannot change them. |
| Platform | Workspace directory, system operator roles, OAuth provider configuration, shared assistant connections, deployment limits, system jobs and global operations. Platform role membership alone grants no workspace access. |
| Workspace | Members, invitations, owner designation, roles, grants, content, workspace audit events and policy. Names, ranks and holder counts are local. |
| Workspace and member | Private assistant conversations. Require both identifiers. Membership loss hides history immediately. Rejoining must not silently recover previous membership data. |
| Workspace and account | Daily request counts contain no chat content. Removing and rejoining with the same account preserves consumption. The empty account UUID identifies the workspace total, which survives account deletion. |
| System | Data protection keys, delivery infrastructure, maintenance and migration state. System context never means unrestricted workspace queries. |

Provisioning does not give the operator a membership. The first owner must be verified before activation. Bind invitations to a recipient, target, permitted role and expiry. Recheck the inviter's authority on redemption and consume each invitation once. Registration in a multi-workspace installation creates no implicit membership. In single-workspace mode, approved registration and its initial membership must commit together. This includes administrative account creation and first external sign-in. Seeded operators are excluded. Signing in again never restores a removed membership.

The operator directory at `/api/v1/admin/workspaces` requires `workspaces.manage` and an eligible platform operator. Reads recheck the session and operator in a single read-only snapshot before binding `app.platform_directory`. The catalog returns IDs, names, lifecycle status and outstanding nomination IDs and deadlines. It omits users, memberships and grants. Directory and workspace audit policies reject an account or workspace selector combined with the platform directory setting.

An operator can suspend an active workspace or resume a suspended one. Both actions require a recent sign-in and create a platform audit record. Neither changes membership, grants or ownership. Resuming a frozen workspace leaves it frozen.

Operator-issued nominations require a verified sign-in less than 15 minutes old. Neither self-nomination nor nominating another platform operator is allowed. The recipient must still be a verified non-operator at acceptance. A nomination expires after 72 hours. Reissue names the previous offer, even when expired, or explicitly supplies null when none exists. Cancellation requires the exact ID. These decisions never add a membership for the operator. Nomination checks only global account eligibility. A suspended member or an existing owner cannot see or accept a replacement offer. The operator receives the same receipt and can withdraw the offer without learning that local status. Platform appointment alone does not change existing workspace memberships.

Acceptance locks the nominee and existing owners' accounts in ascending ID order before the session and workspace. If another owner appeared during the wait, restart from a fresh review. Check eligibility after all locks. Replacing an unconfirmed owner must serialize with email confirmation. A receipt records each replaced membership, and a replacement nomination to a different person also withdraws the previous recipient's offer in their activity.

An owner may offer their own ownership to an active, verified member for 72 hours. Creating or replacing this offer requires a sign-in less than 15 minutes old. The offering owner can withdraw it immediately, even from an older valid session. Replacement and withdrawal name the exact offer under review. Acceptance transfers only the offering owner's authority. Both memberships, assigned roles and other owners stay in place. The approved recipient gains the full local catalog and the former owner immediately loses automatic grants. Platform operators can receive such an offer only through an independent membership and an owner's decision. The operator catalog never displays transfers.

Owners and [explicitly authorized delegates](multitenancy.md#workspace-role-levels-and-delegation) can list members. Delegates can change lower roles and suspension only within their grant ceiling. The roster masks verified addresses and withholds addresses during account setup. It sorts owners first and then by membership ID. To distinguish similar addresses, ask the member to share **Your membership ID** from Overview and compare the entire ID in the confirmation dialog. In one-workspace mode registration creates a roleless membership even before email verification. Adding any role requires a confirmed address and completed account setup at grant time. Owners can still remove grants, suspend or remove the membership before verification. The offline upgrade instead skips unverified legacy accounts.

Deploy the API before the web client. The roster includes `canGrantRoles` for additions and `canManage` for actions such as revocation. A new role can still be refused at save time with HTTP 400 and `workspace_member_verification_required`. Refresh the roster before trying again. An account update in progress can return HTTP 409 and `workspace_change_busy`.

Owners invite verified accounts from the members page. Invitations appear on Home for 72 hours. No email is sent. To avoid disclosing account existence, issuing an invitation for an unverified or unknown address has the same response but cannot be redeemed later. Revoke and reissue after verification. Removal invalidates every invitation bound to that account in the workspace, including former addresses. The address entered on an invitation remains visible to owners until revoked, replaced or expired. Expiry prevents redemption but does not erase the stored row. A new invitation to the same address replaces it. The deployment owner can erase rows expired for more than 24 hours with the [expired invitation cleanup](expired-invitation-cleanup.md), which nothing schedules by default. Deleting the issuing membership or referenced role can cascade to invitations without a separate revocation receipt.

Keep tenant roles outside the global Identity role store. Global normalized-name lookup cannot distinguish two workspaces' roles named Support. New workspaces start without assigned roles. Owners create local roles at rank zero. Cutover copies only eligible roles, with unique names in each workspace. Use composite references from assignments to both membership and role. A role ID alone is insufficient. New templates may initialize new workspaces. Existing roles require explicit review and audit for additional grants. Ignore removed permissions and strip platform grants from tenant roles.

Ownership is a protected membership attribute. An owner can offer their own ownership to an eligible member. Normal membership controls cannot demote, suspend or remove an owner. Owners control workspace governance, including role administration. They have no automatic platform privileges or access to private member content. Keep at least one active, recoverable owner. Serialize concurrent transfers, suspension and account deletion. The last platform operator guard remains independent.

## Operator diagnostics

A verified operator who signed in less than 15 minutes ago can start one support grant for an active or suspended workspace. Choose a fixed reason. The grant belongs to the original operator and session. It expires after 15 minutes, cannot be extended, and never creates a membership. A pending workspace has no diagnostics. Owner recovery remains a separate decision.

The diagnostic query runs in a read-only transaction. It rechecks the operator, session, installation mode, grant and deadline, then binds only `app.support_grant`. PostgreSQL also checks the deadline at statement start. Revocation blocks the next read. A read that already acquired its database snapshot can still finish. The service returns the workspace name, lifecycle state and aggregate member and owner counts, including the number of recoverable owners. The query must project counts in SQL. The support policies allow the underlying membership rows for this calculation, so the scoped context must never be exposed as a general reporting interface.

Starting, exiting, revoking and reconciling an expired grant each commit with a permanent audit receipt. Exit remains available to the holder after loss of operator status. A different verified operator can revoke a grant following a recent sign-in. The runtime login may update only the three fields that close a grant. Row security prevents reopening or editing a closed grant. Expiration takes effect independently of cleanup and is recorded without an operator as actor, even if a subsequent operator action triggered reconciliation. Startup and the next grant request reconcile outstanding expiry receipts. The general activity feed omits support metadata.

In **Platform → Workspace directory**, choose **Diagnostics** beside a workspace and select a reason. **End access** closes the grant immediately. Closing the window leaves the grant open until its deadline. **Review support access** lists current grants and lets a peer revoke them.

| Operation | Route under `/api/v1` | Access |
| --- | --- | --- |
| Review active grants | `GET admin/workspace-support` | Eligible operator |
| Start diagnostics | `POST admin/workspaces/{id}/support` | Recent operator sign-in and fixed reason |
| Read counts | `GET admin/workspace-support/{grantId}` | Starting session only |
| Revoke | `POST admin/workspace-support/{grantId}/revoke` | Different operator with recent sign-in |
| Exit | `POST account/workspace-support/{grantId}/exit` | Any current session of the holder, including after demotion |

## Recovering a locked account

An administrative lock has a distinct ID matching its permanent audit event. [Upgraded installations](before-you-ship.md) must reconcile older lockouts before serving traffic. Locking, deleting or demoting an operator must leave another confirmed operator with no pending invitation or administrative lock.

An administrative lock commits the lock, session revocation, audit receipt and account-wide ownership revocation together. The account operation never reads or writes a workspace. The latest receipt stays in `auth.OwnershipRevocations` after unlock. A new owner who has previously been locked must explicitly accept ownership against that receipt. The internal `OwnerApprovedAfterLockId` belongs only to that membership. Clear it on demotion. Never copy it on rejoin, update it on unlock or expose it through a workspace response.

The authority query checks owners in the routed workspace in the same snapshot as membership grants. A recoverable owner has a confirmed account, no pending invitation, no active administrative lock, an unsuspended owner membership and approval matching the latest receipt. Both values are null before the first incident. Temporary sign-in throttles have no effect. If no owner qualifies, admission fails for everyone. This freeze leaves an independent workspace suspension intact. With a second eligible owner, only the affected owner's membership is blocked. After unlocking, the account can use its existing non-owner memberships. Each revoked owner membership stays fully blocked until a separate ownership decision.

**Recovery is a trusted platform action.** If the workspace has no recoverable owner, an operator can nominate a verified non-operator, including someone who is not yet a member. Verify their authority with the organization through an independent channel before making the offer. The same operator can lock the last owner and nominate the replacement. There is no second approval or former-owner veto. An operator who controls another eligible account could therefore take over a workspace. Restrict operator access accordingly and independently review locks and nominations in the platform audit log.

The replacement must accept. This demotes and suspends the former owners and writes a `workspace.owner_replaced` event per replaced membership in the owner-only workspace activity log. It gives the acting operator no membership. Unlocking an account alone never restores ownership.

For a locked top-level platform operator, one other active platform operator with confirmed email and no pending invitation can open **Users**, select the locked account and choose **Recover operator** under **Platform access**. Keep the usual rank checks on every other action, including ordinary unlock. Reject self-recovery.

1. Reuse the acting operator’s sign-in if it is less than 15 minutes old. Otherwise they must sign out, sign in with their password and any required second factor, then reopen the account. Check the current session's original sign-in time. Token rotation and activity cannot extend it. For external sign-in, session creation alone cannot prove fresh interaction with the provider.
2. Before committing, recheck both accounts, the acting operator's role and session, and the specific lock being lifted. Commit a permanent platform audit record with the actor, target, time and lock ID alongside the recovery. A retry must never clear a later lock.
3. The recovered operator signs in normally. Old sessions stay revoked. If no eligible peer can sign in, the deployment owner follows the [offline recovery procedure](offline-operator-recovery.md).

The platform permission `platform_operators.recover` opens the recovery routes. Both endpoints independently require a current eligible operator and a recent local sign-in. `GET /api/v1/admin/platform-operators/locks` returns the user ID, lock ID and timestamp of each recoverable incident. The account page receives only the matching incident. `POST /api/v1/admin/platform-operators/{id}/locks/{lockId}/recover` releases that incident only. Confirmed targets with no pending invitation need matching lock, audit and ownership revocation records. A stale ID returns 404. If the lock changes, review the new incident before confirming again.

Recover workspace ownership separately. Verify a replacement and record their acceptance before reopening a frozen workspace. Remove the compromised owner's authority and preserve any independent suspension. Account recovery grants neither operator any new workspace access.

## Adding a mapped table

Database preparation and runtime startup reject an EF table until its exact schema and name appear in [TableOwnership](../src/backend/MyProject.Infrastructure/Persistence/TableOwnership.cs). This applies even to a table with no column called `TenantId`. For an existing application, classify every custom mapping **before** the upgrade. A table shared across the installation needs its own account or platform authorization and an explicit review of runtime grants.

For example, to add workspace orders:

1. Map `sales.Orders` with a required workspace ID. Key each row by `(TenantId, Id)`, scope unique order numbers to `(TenantId, Number)` and reference orders with both keys. A membership-specific resource also needs its membership ID. Review deletes, restores and audit retention.
2. Add the exact mapping to the workspace branch in `TableOwnership`. Add a migration in the initialized project. Run the owner policy installer after migrations and before grants. Use the [workspace policy installer](../src/backend/database/assistant-workspace-policy-row-security.sql) as an example of transaction-local selection and separate read and write policies. Give the login only the operations the feature needs.
3. Embed an exact verifier, like [the workspace policy check](../src/backend/database/verify-assistant-workspace-policy.sql), and run it from `RuntimeDatabaseVerifier` on each replica. The table inventory checks that forced row security and a policy exist. Only the exact verifier checks that the policy is the right one.
4. Test as the restricted login on both empty and populated schemas. Prove that missing context denies access, that the same order number works in two workspaces and that a guessed order ID cannot cross a boundary. Drop or widen a policy on a disposable copy and require startup to refuse it. Include the table in cutover, backup and restore checks and document its owner.

## Storage and concurrent change

Use a shared PostgreSQL database and one EF model and migration history. Separate tenant and account access in code. Two contexts would complicate atomic checks and downstream migrations. Limit global queries to narrow services and verify access boundaries in architecture tests.

1. Require non-null tenant IDs on owned records and tenant-leading lookup indexes. Use composite foreign keys, tenant-specific uniqueness and named query filters bound to the current context. Disable only the deletion filter on restore. Check joins, pagination, aggregate counts and direct IDs.
2. Stamp inserts from trusted scope. Reject missing scope, mismatched IDs and reparenting. Include tenant identity in update and delete predicates, including detached writes. Validate bulk operations separately because save interceptors cannot guard them. Inventory SQL and forbid unscoped shortcuts.
3. Enforce [PostgreSQL row security](https://www.postgresql.org/docs/18/ddl-rowsecurity.html) with a non-owner runtime role without bypass privileges, a separate migration role, default denial and transaction-local scope. Test missing scope, retries, pooled connections, direct SQL and maintenance. Application checks remain required.
   Route all online scope bindings through `DirectoryTransaction`, including invitation redemption and operator diagnostics. The offline `LegacyAssistantHistoryConversion` also sets workspace and history membership values inside its maintenance transaction. Review new SQL scope setters and callers explicitly. The architecture tests for in-process scope selection do not inspect arbitrary SQL.

   A workspace binding lasts for one transaction. A standalone authority read opens its own transaction inside the execution strategy. For a workspace write, begin the transaction, call `BindWorkspaceAsync`, acquire locks, then recheck authority. Bind before any savepoint. Never switch scopes inside a transaction or rewrap it in another EF context. The EF transaction ID distinguishes this binding from a stale pooled setting. It does not authenticate a caller. Account deletion binds the target in its own serializable transaction. Production policies and runtime role separation are still required.
4. For a workspace write, begin a read-committed transaction inside each retry. Acquire [row locks](https://www.postgresql.org/docs/18/explicit-locking.html#LOCKING-ROWS) in this order, sorting IDs at each step. Lock the actor account and any account that a new foreign key will reference with `FOR KEY SHARE`. This conflicts with explicit `FOR UPDATE` on administrative lock and account deletion while allowing sign-in counters to change. Next take `FOR SHARE` on the actor session, then lock the workspace, memberships and roles. Use shared locks for ordinary access. Start with `FOR NO KEY UPDATE` on the workspace for lifecycle, ownership and role-wide permission changes, and on affected memberships for local changes. Read fresh authority, stamp, session expiry and membership identity in a separate statement after waits. Treat a replacement membership as a new principal. Bound waits and retry from fresh state only when the previous attempt is known to have rolled back or has a verifiable commit receipt.
   Administrative locks can freeze a workspace immediately after a valid owner change. Persist the exact receipt that was verified at acceptance. A newer incident must still invalidate it. Normal workspace traffic must not acquire the global platform operator gate. Otherwise a single unrelated account operation would stall writes across all workspaces.
5. For account deletion, lock the account and then its memberships in workspace and membership ID order. Any ownership, including shared or suspended ownership, blocks deletion until transfer. Membership insertion must not acquire the account lock after locking memberships. If an insertion was already in flight, retry the specific membership foreign key conflict from a fresh snapshot. Recheck the caller’s authority on every attempt. Remove non-owner memberships, assignments and the global account together. Invalidate all affected sessions.
6. Commit durable delivery intents and required audit with the change. Dispatch after commit with idempotent handlers. Never enqueue email or make provider calls inside a retryable transaction. A successful EF save can precede transaction commit. Do not rely on early cache eviction to certify freshness.

Read current grants from the database. Measure query plans, request fan-out and contention before adding versioned caches. A cache entry for a profile must never supply authority. Keep global and workspace limits separate. For work queues, include scope, actor and operation identity in a versioned payload. Revalidate at execution and retry. Reject missing scope. Check current access before signing file links and bound their lifetime.

### Assistant

The server and platform switches set upper bounds. Workspace policy may narrow access, including disabling personal credentials. Require the current member's assistant and model permissions, explicit key selection and ownership. Never fall back to another key or payer. Reserve the deployment, account, workspace and workspace-account budgets in one transaction. A workspace request reserves all four or none. Requests using personal credentials count too. Failed attempts after reservation still count. To prevent a workspace from consuming the entire shared budget, multiple-workspace mode caps each workspace at half the deployment daily limit rounded up. Single-workspace mode inherits the full limit. Operators can set an absolute ceiling with `Assistant:WorkspaceDailyLimit` from 0 to 1,000,000. The lower of the operator ceiling, deployment budget and owner limit applies. A member can see whether a shared limit is exhausted, never shared usage counts.

In multiple-workspace mode, tiered models require a personal credential unless the operator sets `Assistant:AllowSharedTieredModels` to true. Mark premium and restricted models explicitly in the provider catalog. Platform and workspace keys both count as shared credentials. All three payers still require the local model grants. Give every replica the same configuration. A workspace member can add or rotate an account key for an approved provider under the current workspace policy. Replacing an account key invalidates the old revision everywhere. Removal remains an account action.

A workspace key is owned by the workspace and available only at its sealed provider, endpoint and protocol. Only a current owner manages it. A member must have both `assistant.use` and `assistant.workspace_keys` to spend it, with server opt-in. The workspace key and funding counter tables use forced row security. Support grants and platform authority alone confer no access. Each reserved request increments one workspace counter by payer, provider, model and UTC day inside the quota transaction. The counters provide no session, membership or chat data. See [payment sources and rotation](assistant.md#choose-who-pays).

Unscoped chat and history routes have been removed. Platform connection tests use a fixed prompt and reserve only deployment and account budgets. Recheck policy during streams and before writing history. Account owners retain the ability to remove private keys without workspace access.

## Alternatives considered

- A tenant on a shared refresh cookie can redirect a stale tab's edit. Explicit paths preserve intent.
- Implicit membership would undo revocation. A single remaining tenant cannot determine deployment mode.
- Combined ranks and a propagated wildcard bypass elevation. Keep the two authorities disjoint.
- Shared roles permit cross-workspace changes. Per-workspace copies allow local constraints and controlled upgrades.
- Two EF contexts require coordinated transactions and migration tooling. Keep one history and separate permitted operations.
- Workspace mutations serialize on the workspace row and lock affected memberships. This keeps changes in unrelated workspaces independent. Measure contention before narrowing the lock.

## Upgrade and release gate

1. Rehearse on disposable copies of fresh and populated v2.6.3 applications. Inventory custom data, memberships, media, grants, history and jobs. Require an explicit verified owner map. Stop on ambiguous ownership. Generate the migration against the application’s existing snapshot and preserve its migration history.
2. Report counts, removed admin operations, token contract changes and permission differences in a dry run. Verify external clients have migrated. Verify restore from backups including protected key material. Stop writers, drain queues and inspect delayed retries. Reject legacy envelopes without scope. Repeat the inventory under maintenance.
3. Backfill, verify access and enforce constraints before enabling scoped traffic. Invalidate old access and refresh sessions. Reject mixed software versions. Keep the installation offline on failure. Restore the consistent backup and old version before reopening. After new writes, reconcile them before any rollback.
4. Verify the [isolation matrix](tenant-isolation-tests.md), migration drift, query plans, all client contracts and independent integrated review. Publish compatibility notes and recovery instructions. Track progress on [the project board](https://github.com/users/fpindej/projects/5).

### Moving saved assistant conversations

This optional maintenance step runs **after the reviewed workspace cutover commits and before starting any API or worker**. Keep the default workspace pending. Use the original application schema, the schema owner connection, the original `Assistant:EncryptionKey` and the existing `Assistant:History:RetentionDays`. Keep the JSON outside the application and web roots in a private directory. It contains account and membership identifiers. Restrict its directory ACL on Windows.

```sh
dotnet MyProject.WebApi.dll --workspace-history review /private/upgrade/history.json
# Review the membership mappings, counts, quarantined accounts and any refusals.
dotnet MyProject.WebApi.dll --workspace-history apply /private/upgrade/history.json
```

Review runs the move and verification inside a transaction, then rolls back. Apply requires a successful review less than an hour old with the same retention setting, membership mappings and source fingerprint. Use a new file for each review. If the command loses its connection, review again to check the committed state before proceeding.

For an eligible member, the command preserves conversation IDs, order, timestamps and exchanges, binds the encrypted content to the receiving membership and removes the old rows in the same commit. It never gives operators or unverified accounts a membership. Their conversations and expired conversations remain in legacy storage subject to retention. Keep the protected backup until the move and application access have been verified. A refusal requires investigation before activation. Never assign a conversation by matching a display name or email address.
