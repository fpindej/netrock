# Workspace boundaries

**Design for #590.** NETrock 2.6.3 serves one installation. This document describes the target and the [tests required for activation](tenant-isolation-tests.md). Building individual components does not enable workspace selection.

A workspace is a tenant. A person signs into one account and can belong to several workspaces. Treat workspace selection as part of the operation the person intended. Treat membership as a separate fact that the server verifies.

## One request, one workspace

Use an immutable workspace ID in browser routes (`/t/{tenantId}/...`) and tenant API routes (`/api/v1/t/{tenantId}/...`). For example, two tabs can show A and B. If A submits an edit after B refreshes the session, the edit must still target A. If access to A was revoked, deny it. Never replay it against B.

- Keep refresh lineage and authentication cookies independent of workspace selection. Replacing a shared cookie on switch would change the target of another tab's next request. Preserve the explicit target across SSR, the proxy and authentication retry. Reject additional selectors and ambiguous requests. Bind form actions to the rendered workspace. Never derive write targets from local storage.
- Validate the account, session and security stamp. Include a stable session ID in access tokens and keep revocation state independent of individual refresh-token rows. A single rotated token cannot establish that the session is still valid. Recheck session validity on reads and inside write transactions.
- Resolve a single scope after authentication, before authorization. Classify each operation as public, account, platform, tenant or trusted system work. Reject missing classifications in tests. Unknown or absent scope grants no tenant authority. A system job must enter a fresh explicit tenant scope for each tenant.
- Return global account details from the existing unversioned account API. Return effective workspace permissions separately. Never authorize a workspace action from an account projection, a JWT role name, a cached profile or the platform wildcard. Derive roles by ID and recompute grants on the server. Strip tenant grants from newly issued global tokens and reject old tokens at cutover.
- On a switch, cancel loads and streams, discard drafts and workspace state, and ignore late completions. Remount the workspace shell. Clear cached data on logout. The account shell may link back to a workspace but cannot issue operations on behalf of a remembered workspace.

### One-workspace installations

Use one schema and one authorization model. The proposed default is a single configured workspace. Compatibility routes may select its ID only when persisted deployment mode permits them. Count-based fallback would silently change routing after a suspension or deletion. Every account still needs an active membership. Enabling multiple workspaces removes implicit selection. Old ambiguous routes must return a documented error.

While the legacy implementation exists, deny activation. Introduce the new contract as a coordinated upgrade with all clients and guards ready. Never silently interpret a missing membership as a legacy grant.

## Who owns what

| Owner | Records and decisions |
| --- | --- |
| Account | Authentication, verified addresses, password, OAuth links, 2FA, global profile, avatar, session lifecycle and private credentials. Workspace administrators cannot change them. |
| Platform | Workspace directory, system operator roles, OAuth provider configuration, shared assistant connections, deployment limits, system jobs and global operations. Platform role membership alone grants no workspace access. |
| Workspace | Members, invitations, owner designation, roles, grants, content, workspace files, workspace audit events and policy. Names, ranks and holder counts are local. |
| Workspace and member | Private assistant conversations and member usage. Require both identifiers. Membership loss hides history immediately. Rejoining must not silently recover previous membership data. |
| System | Data protection keys, delivery infrastructure, maintenance and migration state. System context never means unrestricted workspace queries. |

Provision workspaces through platform operators initially. The first owner must be verified before activation. Bind invitations to a recipient, target, permitted role and expiry. Recheck the inviter's authority on redemption and consume each invitation once. Registration in a multi-workspace installation creates no implicit membership. In single-workspace mode, approved registration and its initial membership must commit together. Apply the same rule to first OAuth sign-in, seeds and admin provisioning.

Keep tenant roles outside the global Identity role store. Global normalized-name lookup cannot distinguish two workspaces' roles named Support. Give every workspace its own built-in role copies and tenant-local unique names. Use composite references from assignments to both membership and role. A role ID alone is insufficient. New templates may initialize new workspaces. Existing roles require explicit review and audit for additional grants. Ignore removed permissions and strip platform grants from tenant roles.

Ownership is a protected membership attribute. Only owners may transfer ownership or change another owner. Owners control workspace governance, including role administration. They have no automatic platform privileges or access to private member content. Keep at least one active, recoverable owner. Serialize concurrent transfers, suspension and account deletion. The last platform operator guard remains independent.

Operators must explicitly elevate into one workspace with a reason, session binding, bounded permissions and expiry. Require durable audit before access, display the target and expiry, and support exit and revocation. Keep the operator's identity. Owner recovery is an explicit, audited operation with a verified replacement. Ordinary best-effort audit logging is insufficient for elevation.

## Storage and concurrent change

Use a shared PostgreSQL database and one EF model and migration history. Separate tenant and account access in code. Two contexts would complicate atomic checks and downstream migrations. Limit global queries to narrow services and verify access boundaries in architecture tests.

1. Require non-null tenant IDs on owned records and tenant-leading lookup indexes. Use composite foreign keys, tenant-specific uniqueness and named query filters bound to the current context. Disable only the deletion filter on restore. Check joins, pagination, aggregate counts and direct IDs.
2. Stamp inserts from trusted scope. Reject missing scope, mismatched IDs and reparenting. Include tenant identity in update and delete predicates, including detached writes. Validate bulk operations separately because save interceptors cannot guard them. Inventory SQL and forbid unscoped shortcuts.
3. Before releasing multiple workspaces, prototype [PostgreSQL row security](https://www.postgresql.org/docs/18/ddl-rowsecurity.html) with a non-owner runtime role without bypass privileges, a separate migration role, default denial and transaction-local scope. Test missing scope, retries, pooled connections, direct SQL and maintenance. An owner-only test cannot establish runtime protection. Record the enforcement decision and evidence before cutover. Application checks remain required.
4. For every tenant write, validate current authority under a transaction. Acquire locks in one order. Start with tenant IDs in sorted order, then memberships, roles and sessions in stable key order. Select the strongest required mode up front. Ordinary writes take shared tenant and membership locks. Membership changes take an exclusive target membership lock. Tenant suspension, owner changes and role-wide permission changes take an exclusive tenant lock. [Key-share locks](https://www.postgresql.org/docs/18/explicit-locking.html#LOCKING-ROWS) alone allow non-key status changes. Bound lock waits and retry from fresh state.
5. For account deletion, prevent new memberships during the decision and recheck all affected ownership sets inside the transaction. An unlocked preflight followed by background deletion can disable the last owner. Reject if a safe transition cannot be established. Invalidate all affected sessions.
6. Commit durable delivery intents and required audit with the change. Dispatch after commit with idempotent handlers. Never enqueue email or make provider calls inside a retryable transaction. A successful EF save can precede transaction commit. Do not rely on early cache eviction to certify freshness.

Read current grants from the database. Measure query plans, request fan-out and contention before adding versioned caches. A cache entry for a profile must never supply authority. Keep global and workspace limits separate. For work queues, include scope, actor and operation identity in a versioned payload. Revalidate at execution and retry. Reject missing scope. Check current access before signing file links and bound their lifetime.

### Assistant

The server and platform switches set upper bounds. Workspace policy may narrow access, including disabling personal credentials. Require the current member's assistant and model permissions, explicit key selection and ownership. Never fall back to another key or payer. Reserve deployment, workspace and membership usage atomically. Keep platform connection tests outside workspace budgets. Recheck policy during streams and before writing history. Account owners retain the ability to remove private keys without workspace access. Never copy secrets across workspaces.

## Upgrade and release gate

1. Rehearse on disposable copies of fresh and populated v2.6.3 applications. Inventory custom data, memberships, media, grants, history and jobs. Require an explicit verified owner map. Stop on ambiguous ownership. Generate the migration in the initialized project. The template ships no application migrations.
2. Report counts and permission differences in a dry run. Verify restore from backups including protected key material. Stop writers, drain queues and inspect delayed retries. Reject legacy envelopes without scope. Repeat the inventory under maintenance.
3. Backfill, verify access and enforce constraints before enabling scoped traffic. Invalidate old access and refresh sessions. Reject mixed software versions. Keep the installation offline on failure. Restore the consistent backup and old version before reopening. After new writes, reconcile them before any rollback.
4. Verify the [isolation matrix](tenant-isolation-tests.md), migration drift, query plans, all client contracts and independent integrated review. Publish compatibility notes and recovery instructions. Track progress on [the project board](https://github.com/users/fpindej/projects/5).
