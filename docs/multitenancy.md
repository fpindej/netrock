# Multitenancy

Use this guide when adding entities or permissions, managing workspace access or upgrading a populated installation.

## Deployment status

Every installation starts with a single pending workspace and a platform operator. Sign in as the operator and invite a separate ordinary account under **Users**. Have that person finish setting up their password. Open **Platform → Workspace directory**, choose **Nominate owner**, find the verified account and send the offer. The recipient has 72 hours to open **Home → Review offer → Accept ownership**. The operator stays outside the workspace.

The owner opens **Workspace** from the sidebar to manage members, roles, assistant policy and activity. A new ordinary account in one-workspace mode joins without permissions. In [multiple-workspace mode](enable-multiple-workspaces.md) the owner must invite the account. Switching changes the workspace ID in the URL. Tabs can work in different workspaces at the same time.

**Upgrading from v2.6.3** requires a coordinated [offline cutover](workspace-cutover.md). Review [API changes](tenant-boundaries.md#changes-clients-must-plan-for) before deploying any client or server.

Classify [every HTTP action](#request-scopes). Every new permission class needs `[PermissionScope]` (usually `RoleScope.Tenant`) or the API does not start. See [permission scopes](security.md#role-and-permission-scope), [workspace boundaries](tenant-boundaries.md) and [isolation tests](tenant-isolation-tests.md).

See [Upgrading an Existing Project](#upgrading-an-existing-project) for the older schema. Fresh installations already include the workspace model.

## Where to manage access

| What you want to do | Where to go | Who decides |
|---|---|---|
| Set up a sign-in or lock an account across the installation | Users | A platform administrator with the required permission and rank |
| Delegate global account or service administration | Platform roles, then Users | A platform administrator who can grant those permissions |
| Admit someone to a particular workspace | Workspace → Members → Invite member | The owner sends an offer to a verified account. The recipient accepts on Home |
| Define a local role or change its grants | Workspace → Roles | The owner creates a permission bundle for this workspace |
| Assign roles, suspend or resume a member | Workspace → Members | An owner or a [delegate within their limits](#workspace-role-levels-and-delegation) |
| Remove a membership | Workspace → Members | An owner. Other memberships and the account stay intact |
| Hand over local administration | Members → Actions → Offer ownership | The current owner initiates the transfer. The recipient accepts on Home. The former owner stays a member |

**Where did Admin and User go?** These are historical Identity definitions used by the [upgrade](workspace-cutover.md). New accounts start without platform roles. New workspaces start without custom roles. Approved owners receive all reviewed workspace permissions automatically. Calling a role “Admin” grants only the permissions selected for that role. A member can see their local grants under **Your access** even without permission to list other roles.

**Can a Superuser work inside a workspace?** Ask its owner for a member invitation, accept on Home, then use **Platform → Workspace directory → Open workspace** or the sidebar. The server checks membership on entry. An accepted ownership transfer can make that member the local administrator. Initial nomination and owner recovery require a separate non-operator account. [Diagnostics](tenant-boundaries.md#operator-diagnostics) show status and counts for 15 minutes.

**Example.** Eva owns North and holds a Support role in South. In North she can invite members. In South she has the permissions selected for Support. If South removes her, its open tab loses access on the next checked request. Her North membership and global sign-in remain. A new invitation to South creates a new membership.

## Workspace role levels and delegation

**Existing owners gain access on upgrade.** Every approved owner of an active workspace receives all permissions in the reviewed workspace catalog, even with no assigned roles. This includes assistant use, history, personal keys, workspace-funded keys and model tiers. Members need an explicit local `assistant.workspace_keys` grant as well as `assistant.use` to spend a workspace key. The new grant is never imported during cutover. Only owners can manage the key. Review owners and assistant policy before rollout. Deployment and workspace switches, limits, billing rules, private chats and personal key ownership still apply. The catalog contains no wildcard or platform grants. Adding a local permission to it extends owner access in every workspace.

The server checks ownership on each admission and again during protected operations. No role, rank or stored grant changes when someone becomes an owner. Accepting a transfer gives the new owner full local access. The former owner keeps only their independently assigned permissions. Recovery can suspend a replaced owner. A locked, revoked or suspended owner cannot use automatic permissions.

### Give someone limited member management

1. Open **Roles** in the intended workspace. Create the ordinary roles first. New roles start at **No authority** and still grant their selected permissions.
2. Create or edit a supervising role. Select **Manage lower-level members** and the permissions it may pass on. This gives the supervisor those permissions too. Review all holders before enabling the grant.
3. Choose **Move**, select a level or a new space above the roles to manage, check the preview and save. With a mouse, drag the handle to a line for a new level or onto a group to tie. The Move dialog works with touch and keyboard. Moving up may require all holders to verify their email. Reissue invitations if their reviewed role changed.
4. In **Members**, assign the supervising role to a verified member. Remove the delegation permission, remove the assignment or move the role to the base to end its authority. Check for other delegating roles too.

For example, a lead who can manage members and view roles can assign a lower role with only **View roles**. They cannot assign one with assistant access unless a higher delegating role they hold also includes all that role's grants. A separate personal assistant grant cannot extend the delegation.

| Action | Owner | Verified delegate above the base | Other member |
|---|---|---|---|
| Use local permissions | Entire local catalog | Own grants | Own grants |
| Read roles | Yes | Yes | Requires `roles.view` |
| Read masked roster | Yes | Yes | No |
| Set roles, suspend or resume | Ordinary members | Eligible lower members only | No |
| Invite or remove members, edit or move roles, delegate, transfer ownership, manage settings or read activity | Yes, subject to each operation's safeguards | No | No |

Delegation starts off. Rank alone grants nothing. Equal ranks are peers. No level inherits permissions. A delegate cannot manage themselves, an owner, another delegate, a protected recovery membership or a pending transfer recipient. For **every** role the target holds or would hold, one of the actor's roles with `workspace.members.manage` must be strictly higher and cover that entire role's grants. This includes roles being removed and roles of suspended members. If the last eligible owner loses access, the workspace stays closed to delegates through recovery. A delegate can lift only a suspension imposed by a delegate. Owner-imposed and earlier suspensions require an owner. An administrative account lock invalidates prior delegation assignments. After unlocking and verifying the account, an owner must remove and reassign each delegating role to restore that power. Other grants remain independent. Reissue invitations carrying delegation after a lock, including ones sent while the account was locked. A member without roles is at the base. The same account can have different rights in each workspace.

### Placement and conflict handling

Under `/api/v1/t/{tenantId}`, read `GET roles` for the membership, catalog revision and assignment locks. Owners use `GET roles/{roleId}/placements` and submit an allowed option to `PUT roles/{roleId}/position` with the original `expectedMembershipId`, `expectedRevision`, `placement` and nullable `anchorRoleId`. The server chooses numeric ranks. A move can shift adjacent groups to make space, preserving other ties and recording a local `workspace_role.repositioned` event for every changed role.

Keep the displayed rank and revision with the expected role, the role revision with the expected member state, and the role revision when issuing an invitation with a role. Never retry a stale change with a newly fetched revision without showing the new state. Writes recheck the session, membership and authority under locks. A 403 means the operation is forbidden, a 404 can mean access ended, and a 409 requires a fresh review. Invitations are checked against the exact role name, rank and grants again at acceptance.

## Navigate a workspace

In single-workspace mode, signing in opens the workspace overview after the server verifies active membership. The sidebar keeps workspace tools available on personal pages. Use **Account overview** for account activity, invitations and ownership offers. Accounts without access still land on Home.

In multiple-workspace mode, choose a workspace in the sidebar even if you currently belong to only one. On phones, open the navigation menu. The current workspace appears above the destinations you can use. With one membership, its name opens the workspace directly. With several, use the picker to switch. A platform operator with no membership can open **My workspaces → Check invitations** or **Workspace directory**. Accepting a member invitation gives the same picker and local tools as any other member with those grants.

Use **Overview** to check your access, **Roles** to jump to the local role list, and **Members** for membership and ownership changes. **Assistant access** controls the workspace policy. **Assistant** opens chat when the service admits the current membership. **Activity** shows the local audit. Search with Ctrl+K or Cmd+K to reach the same destinations. Home, Profile, Settings and platform pages leave the workspace URL.

A visible workspace rechecks its authority on focus, on return to the tab and every 30 seconds. A failed check or changed membership removes the old page while it reloads. Every protected request still requires independent API authorization. See [adding a workspace destination](../src/frontend/README.md#adding-a-workspace-destination).

## Direction

| Topic | Decision |
|---|---|
| Isolation | One shared database. Workspace-owned records use explicit workspace keys and PostgreSQL row security. Bind scope inside a transaction with the restricted runtime login |
| Identity | One global account per person, with a membership in each tenant it belongs to. Roles are assigned on the membership |
| Platform operator | The seeded `Superuser` manages the installation. [Temporary diagnostics](tenant-boundaries.md#operator-diagnostics) expose counts and status for 15 minutes. Workspace content requires independent membership. |
| Role ownership | Account data stays global. Each workspace has its own role copies and membership grants |

## Request scopes

**Upgrade before starting the API.** Add exactly one `[RequestScope(RequestScopeKind.Account)]` or another classification below to each custom action. Import `MyProject.Infrastructure.Tenancy` using your project name. For minimal routes use `.WithMetadata(new RequestScopeAttribute(RequestScopeKind.Account))` alongside `.RequireAuthorization()`. Register all routes before `ValidateRequestScopes()`. Startup checks the mapped endpoints before initializing the database. Missing, duplicate or inconsistent declarations stop startup.

| Kind | Use for | Required protection |
| --- | --- | --- |
| `Public` | Login, refresh, registration, OAuth exchanges, health and non-production API docs | No authorization requirement. On a controller with plain `[Authorize]`, also declare `[AllowAnonymous]` on the public action. Credential exchanges still verify their inputs. |
| `Account` | The caller's sessions, security settings, account deletion and exit from a support grant | Authentication and ownership checks. No role permission. |
| `Platform` | Global account and role administration, jobs, platform audit, OAuth provider configuration, shared assistant settings and [operator diagnostics](tenant-boundaries.md#operator-diagnostics) | Authentication and at least one platform permission. All required permissions must be platform-scoped. |
| `Workspace` | Operations in one workspace, under `api/v1/t/{tenantId:workspaceId}` | Default authentication scheme, then plain `[Authorize]` for any active member or `[RequireWorkspacePermission]` with an allowlisted workspace grant. No roles, schemes, global permissions or other policies. Only this kind may use the prefix, a `tenantId` or `workspaceId` parameter or a workspace requirement. |

A classification grants no permission. Authentication runs first. An unauthenticated request still reaches the normal authorization challenge so clients can refresh. The tenant context starts unresolved and stays that way on public, account and platform requests. Only the recurring job dispatcher can enter `System`. Middleware such as the development Hangfire dashboard runs outside MVC and keeps its own access checks.

### Workspace admission

`GET /api/v1/t/{tenantId}/authority` returns the current member’s workspace name, tenant ID, membership ID, approved ownership flag, `canManageMembers` and effective workspace permissions. It reads them from the admission query and sends `Cache-Control: no-store`. Use the IDs to distinguish duplicate names and separate memberships across a leave and rejoin. Never persist these grants as credentials. The read does not change the session or select a workspace for other tabs.

The `workspaceId` constraint accepts only a nonempty UUID in canonical lowercase hyphenated form. Send lowercase IDs even on clients whose UUID formatter defaults to uppercase. Startup checks reserve selector names on MVC parameters and top-level input properties. Always take the workspace from `ITenantContext`. Never use a request payload or a global account administration service to establish workspace authority.

After authentication, the request scope middleware passes anonymous requests to the normal challenge. It returns 400 when the query has a `tenantId` or `workspaceId` key, or the request has an `X-Tenant-Id` or `X-Workspace-Id` header. Otherwise it reads the active membership for the route's workspace and the authenticated account. Missing, pending, suspended or [frozen workspaces](tenant-boundaries.md) and missing, suspended or revoked memberships return the same 404 body as an unknown route. An admitted member enters the `Tenant` scope once, and the request keeps that member's current authority privately. The grants never reach claims.

`[RequireWorkspacePermission]` is satisfied only from that authority, for the routed workspace and the authenticated account. JWT permissions, the platform wildcard and role names never count. `[RequirePermission]` and `IUserContext.HasPermission` always deny in a workspace request. Admission checks only request entry. Every workspace write must read the authority again inside its transaction after taking the required locks, because a membership can change during the request.

Access tokens identify the account and session. After validation, the server discards token authority claims and loads live permissions for the endpoint. Platform operations use named grants from platform roles only. Global account and role administration require `platform.users.*` and `platform.roles.*` permissions. Historical `users.*` and `roles.*` grants never transfer automatically.

An approved workspace owner can read `GET /api/v1/t/{tenantId}/audit?expectedMembershipId={ownerMembershipId}`. Optional `membershipId` selects actions by or about one membership, including a removed membership. The server verifies the owner again and reads the count and rows inside the same workspace snapshot. The response includes local membership and subject IDs, action codes and UTC timestamps. It omits global accounts, receipt IDs, personal details, prompts and credentials. Platform audit access grants no access to this endpoint.

## What Is in Place

The rules that hold across these pieces are in [Security: Multitenancy seam](security.md#multitenancy-seam).

| Capability | Where | What it does today |
|---|---|---|
| Workspace authority | `WorkspaceAuthorityReader` | Binds or checks the PostgreSQL workspace scope, then checks owner availability and loads the active membership and its roles in one query. |
| Workspace admission | `UseRequestScope`, `RequireWorkspacePermission` | Admits active members of the routed workspace and authorizes only from their workspace grants. The authority endpoint is read-only. Operator nomination and verified acceptance activate a pending workspace. |
| Platform authority by role ID | `IRoleAuthorityResolver` | Resolves only platform roles and grants for the account API, hierarchy checks and global administration. Tokens carry no authority |
| Platform operator lockout guard | `IPlatformOperatorGuard` | Deleting, demoting or administratively locking an operator must leave an operator with confirmed email, no pending invitation and no administrative lock. Temporary failed-login throttling does not affect eligibility. See [upgrade requirements](before-you-ship.md). |
| Role and audit-trail authority | `RoleManagementService`, `AdminService` | Managing a role requires outranking it and holding every permission it grants; the admin audit-trail view covers you and users you outrank |
| Audited platform actions | `JobManagementService`, `ProviderConfigService` | Recurring job actions and OAuth provider changes are audited with the actor and `authorityScope: "platform"` |
| Role and permission scope | `RoleScope`, `[PermissionScope]` | Every role and permission category is `Tenant` or `Platform` (`jobs.*`, `oauth_providers.*`, `audit.*` and `assistant_settings.*` are platform); a tenant role never grants a platform permission |
| Admin navigation split | `adminRoutes` in `#lib/config/routes.ts` | Both Administration and Platform pages require platform grants. Workspace roles and members have separate routes |
| Rankable custom roles | `RoleRankRules`, `RoleManagementService` | A platform role manager can place a custom platform role below their own rank and the operator ceiling. Legacy `User` and `Admin` roles contribute no platform rank |
| Actor tags on logs | Request and recurring job logs | `ActorScope` (`user`, `anonymous` or `system`) and, when authenticated, `UserId`, never an email or username; the tenant id joins them later ([PII Compliance](security.md#pii-compliance)) |

<!-- {INIT_TEMPLATE} -->

## Roadmap

The [workspace design](tenant-boundaries.md) supersedes the original refresh-token selector and shared role templates. These are coordinated release gates under #590.

| Area | Issues | Required outcome |
|---|---|---|
| Foundations | #826, #596, #597, #598, #601 | Isolation tests, current authority, stable IDs and safe read and write boundaries |
| Data and recovery | #591, #600, #828 | Explicit memberships, last-owner protection and rehearsed upgrade |
| Request and session | #592, #593 | Select the workspace on each request. Preserve the target across refresh and revalidate access. |
| Administration | #594, #595, #602, #827 | Replace account-wide tenant admin actions with membership operations, scope roles and invitations, require operator elevation |
| Related services | #599, #829, #831 | Scoped jobs, credentials, usage, files and audit |
| Client and activation | #830, #832 | Rendered workflows, [isolation verification](tenant-isolation-tests.md) and reviewed cutover |

<!-- {INIT_END} -->

## Upgrading an Existing Project

**From a build with workspaces.** Generate and apply the EF model delta before updating the API. `auth.WorkspaceMemberships.SuspendedByDelegate` defaults to false. `auth.WorkspaceRoleAssignments.DelegationApprovedAfterLockId` is nullable. Leave both at their defaults for existing rows. No role, rank or assignment backfill is needed. If a fork stored custom permission strings directly, check for collisions with the newly recognized `workspace.members.manage` before upgrading. Resolve any matches with the workspace owner first. Deploy the API before the frontend. Review [automatic owner access](#workspace-role-levels-and-delegation) and confirm that ordinary memberships have no delegated access by default.

**From v2.6.3 to v3.0.0.** Keep the application’s existing migrations and snapshot. [Classify custom tables](tenant-boundaries.md#adding-a-mapped-table), then generate one migration for the full model delta. Use your initialized project name.

```bash
dotnet ef migrations add AddWorkspaces \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

Review the generated SQL, including session and incident records, membership constraints, audit retention and assistant tables. Follow [owner preparation](before-you-ship.md#database-preparation) and [offline cutover](workspace-cutover.md) on an isolated restore before scheduling downtime. Applying EF migrations alone leaves an upgraded installation unavailable. Never run the v2.6.3 application on the upgraded schema.

<!-- {INIT_TEMPLATE} -->

### Historical upgrades from v1.3.0

This reference describes the earlier role-scope migration. It does not replace the v3.0.0 cutover. Projects older than the data-driven role model (`RoleDefinition` entries in `AppRoles.Definitions`, `Rank`, `IsSystem` and `GrantsAllPermissions` metadata) must adopt that model first.

Scope, guard, admin navigation and actor log changes shipped in v1.4.0 (#572 to #579); gapped built-in ranks and custom role ranks in v1.5.0 (#580); single-copy console logging ([Operations](#operations), #629) after v1.5.0. The NETrock template's release notes cover the rest.

### Your Own Code

<details>
<summary>Backend changes</summary>

- Add `Scope:` (usually `RoleScope.Tenant`) to every `RoleDefinition` you added to `AppRoles.Definitions`. A definition that grants all permissions must be a platform-scope system role with the highest rank; startup validation names any definition that breaks a scope rule.
- Built-in ranks moved from 3, 2 and 1 to 300, 200 and 100. Multiply your definitions' ranks by 100 or they fall below `User`; a tenant definition must stay below 300. Replace fixed rank comparisons such as `rank >= 2`.
- Mark every permission class you added to `AppPermissions` with `[PermissionScope]` (usually `RoleScope.Tenant`) or the API fails to start. Use `RoleScope.Platform` only for permissions no tenant role should hold: listing one in a tenant role's `DefaultPermissions` stops startup, the next start revokes it from tenant roles (step 3 below), and the role editor hides it on them.
- `IRoleManagementService` role detail, create, update and delete, `IAdminService.GetRolesAsync` (now ordered by rank descending, then name ordinal) and the `IJobManagementService` mutations take the caller's user id. `IRoleManagementService` gains `GetCallerAuthorityAsync`, `GetRolePlacementsAsync` and `SetRolePositionAsync`, and `IAdminService` gains `GetUserRoleAssignmentAsync`; implementations such as test fakes or decorators must add them. `IUserService.GetUserRolesAsync` is removed. `RoleDefinition`, `PermissionDefinition`, `AdminRoleOutput`, `RoleDetailOutput`, `PermissionGroupOutput`, `CreateRoleInput` and `UpdateRoleInput` gained parameters (the inputs take the rank; `null` on update keeps it).
- `ErrorMessages.User.LastSuperuserCannotDelete` and `ErrorMessages.Admin.LastSuperuserCannotDelete` are now `LastPlatformOperatorCannotDelete`, and `ErrorMessages.Roles.SuperuserPermissionsFixed` is `PlatformOperatorPermissionsFixed`. Wire codes are unchanged.
- The user audit trail (admin view and `/users/me/audit`) now shows only events targeted with `targetEntityType: AuditTargetTypes.User` (`"User"`, which the template always wrote). Events with another type or none, such as `nameof(ApplicationUser)`, `"user"` or a bare `targetEntityId`, stay hidden there, stored ones included, until their `TargetEntityType` is `User`.

</details>

<details>
<summary>Frontend changes</summary>

- Give every admin page you added to `adminRoutes` in `$lib/config/routes.ts` a `scope` (generated `RoleScope` type) matching the `[PermissionScope]` of its gating permission: `'Tenant'` lists it under Administration, `'Platform'` under Platform. Add its label and icon to `adminPageNav` in `$lib/components/layout/admin-nav.ts`. `pnpm run check` fails until both exist.
- Remove admin entries you added by hand to `AppSidebar.svelte` and `CommandPalette.svelte`, or they show twice: both now list admin pages through `getAdminSections` and `adminPageNav`, keyed by `AdminRouteKey`. `$lib/config` no longer exports `AdminRoute`.
- Hand-built role ranks in fixtures and code (such as the template's `roles.test.ts`) need the new values.
- `hasPermission` in `$lib/utils/permissions.ts` is an exact match, so a literal `*` grants nothing. `/users/me` already lists every operator permission; give a Superuser test fixture the full permission list.

</details>

### Tests

| Test | Project | Fails when | Update |
|---|---|---|---|
| `audit.test.ts` | Frontend | An action in `AuditActions.cs` lacks a label in `#lib/utils/audit.ts` or an `audit_action_*` key in the `en` and `cs` `audit.json` | Add both; import any locale you added |
| `routes.test.ts` | Frontend | An `adminRoutes` page's `scope` differs from its gating permission's `[PermissionScope]` in `AppPermissions.cs`; also pins the sections a user with every permission sees | Add your pages to its expected sections |
| `AppPermissionsTests` | Unit | Platform permissions differ from its pinned list | Add permissions of classes you marked `Platform` |
| `AppRolesTests` | Unit | `Superuser` is not the only platform definition, or ranks differ from (100, 200, 300) | Update for `Platform` definitions; add your ranks |
| `RoleClaimReaderTests` | Architecture | An unlisted method reads stored role claims raw | Readers apply `RolePermissionPolicy.Effective` and join `FilteringReaders`; methods that only replace, add or revoke claims join `Writers` |
| `BootstrapLoggerTests` | Architecture | A type in Infrastructure or WebApi other than `Program` uses the static Serilog `Log` (the console-only bootstrap logger) | Use `ILogger<T>` or the DI `Serilog.ILogger`; your `InitializeDatabaseAsync` seeding steps can take the logger passed to the built-in ones |

Because both frontend tests read those backend files, the template's CI `frontend` paths filter (`.github/workflows/ci.yml`) matches `src/backend/MyProject.Application/Features/Audit/AuditActions.cs` and `src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs`, and its CLAUDE.md runs the frontend checks when either changes. Do the same, or a backend-only change to either file skips those tests.

<!-- {INIT_END} -->

## Database and First Start

<!-- {INIT_TEMPLATE} -->

Add a migration for the new `auth.Roles.Scope` column (existing rows get `Tenant`) and apply it before the new version starts; Development applies it at startup. It also adds a comment to `auth.Roles.Rank`, changing no data.

```bash
dotnet ef migrations add AddRoleScope \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

<!-- {INIT_END} -->

**Role seeding** runs automatically at startup. Upgrades from v2.6.3 still require [offline cutover](workspace-cutover.md). On the first start the seeder performs these steps.

1. Converges `Superuser`, and any role whose definition you marked `Platform`, to `Platform` scope and rotates their holders' security stamps.
2. Converges built-in ranks to 300, 200 and 100. Custom roles keep their stored rank (0 until set). Rank is in no token, so nobody is signed out.
3. Revokes platform permissions (`jobs.*`, `oauth_providers.*`, `audit.*`, `assistant_settings.*`, your `Platform` classes) from every tenant role and rotates those holders' stamps. Per role it writes one `SystemRevokePlatformPermissions` row to `audit.AuditEvents` (no actor, targets a role, so only a table query shows it) and logs one Warning with the role id and revoked permissions.

Users affected by step 1 or 3 get one 401 (`auth_not_authenticated`); their refresh token still works, so the client refreshes into the new permissions (the bundled frontend does this silently). Nobody else notices, and later starts change nothing.

**Abort cases.** Startup stops with a message naming the roles in three cases, which the first-start steps never cause. Fix each in the database:

| Cause | Fix |
|---|---|
| A role stores a `Scope` other than exactly `Tenant` or `Platform` | Set it to `Tenant`; the seeder converges the built-in roles to their defined scope |
| A custom tenant role stores a negative rank, or one at or above the lowest platform role rank (300) | Set its stored rank between 0 and 299 |
| A tenant role outside `AppRoles.Definitions` has `GrantsAllPermissions` set | Clear the flag or delete the role |

### Operations

- `Seed:Users` assigns the configured role to an existing account that lacks it when the account's email is confirmed, on every start. Remove the seed variables once the accounts exist (see [Before You Ship](before-you-ship.md)). The Warning for an invalid role names the entry's index and the valid roles, not the configured value.
- Request-completion events and database initialization (Development migrations, seeding, the revocation Warnings) log through the configured Serilog logger, not the console-only bootstrap logger: they follow `Serilog:MinimumLevel` (health probes included) and go to OpenTelemetry. A `Warning` minimum level drops seeding's Information events such as `Seed: created role`. Request log details: [PII Compliance](security.md#pii-compliance).
- `Program.cs` clears the default .NET logger providers, so each event is printed to the console once, in Serilog's format, and the .NET debug and EventSource providers get nothing. Tooling that parsed the .NET console format must read Serilog's lines.
- When startup stops (the abort cases above), the exception is still logged only to the console.

### API Consumers

Review [workspace API changes](tenant-boundaries.md#changes-clients-must-plan-for) before changing JWT, account or membership handling.

<!-- {INIT_TEMPLATE} -->

For v3.0.0, review the [breaking changes](tenant-boundaries.md#changes-clients-must-plan-for) to JWTs, `/api/users/me` and administrator operations before upgrading. The table below records historical changes for projects upgrading from v1.3.0. The v3.0.0 scope rules supersede those examples.


| Change | Endpoint or field | Kind | Code and status |
|---|---|---|---|
| `scope` (`"Tenant"` or `"Platform"`) on all three; `canManage` and `canEditDescription` on `RoleDetailResponse` | `AdminRoleResponse`, `RoleDetailResponse`, `PermissionGroupResponse` | Additive | - |
| `rank` of `Superuser`, `Admin` and `User` is 300, 200 and 100 (was 3, 2 and 1); custom roles stay 0 until set. Compare ranks with each other, never with fixed numbers | `GET /api/v1/admin/roles`, `GET /api/v1/admin/roles/{id}` | Value change | - |
| Optional `rank`: default 0 on create; `null` on update keeps it; a `PUT` with only `rank` is valid | `POST /api/v1/admin/roles`, `PUT /api/v1/admin/roles/{id}` | Additive | - |
| Rank below 0; at or above the lowest platform rank; not below the caller's own (except 0 on create) | same | New errors | `validation_failed`; `roles_rank_out_of_range`, 400; `roles_rank_insufficient`, 400 |
| Changing a built-in role's rank (resending its current rank is accepted) | `PUT /api/v1/admin/roles/{id}` | New error | `roles_system_role_rank_cannot_be_changed`, 400 |
| A rank change is always checked against the role's current rank; the description-only exemption for a role you hold does not cover it | `PUT /api/v1/admin/roles/{id}` | Rule | - |
| Raising a rank above 0 while a holder has an unverified email (lowering is never blocked) | `PUT /api/v1/admin/roles/{id}` | New error | `roles_rank_requires_verified_holders`, 400 |
| Assigning a custom role ranked above 0 requires a verified email, as for built-in roles | Role assignment | New error | `admin_email_verification_required` |
| Caller's authority over the role is checked | Role update, delete, set-permissions | New errors | `roles_rank_insufficient`, 400; `roles_target_permissions_unheld`, 403 |
| More set-permissions errors | Set-permissions | New errors | `roles_platform_permission_not_assignable`, 400; `roles_permissions_update_conflict`, 400 (nothing changed, retry) |
| Unknown or deleted user: 404; caller who does not outrank the user: 403, except on their own trail. Both were 200 | `GET /api/v1/admin/users/{id}/audit` | Status change | 404; `admin_hierarchy_insufficient`, 403 |
| What the caller may do with each role: `canManage`, `canEditDescription`, `heldByCaller`, `lockReason`, `missingPermissions` on list items; the detail adds `heldByCaller`, `lockReason`, `missingPermissions`, `rankRange` (`{ min, max, limitedByCeiling }`, `null` when the rank cannot change), `hasUnverifiedHolders` (`null` when not evaluated) and `grantablePermissions`. Use them instead of re-deriving the rules client-side | `GET /api/v1/admin/roles`, `GET /api/v1/admin/roles/{id}` | Additive | - |
| `lockReason`: `RankAboveCaller`, `RankEqualsCaller`, `PermissionsNotHeld`, `RolesManageNotHeld`, `null` when `canManage`. Open set: treat an unknown value as locked. The spec lists a closed enum, so regenerate clients when one is added | same | Additive | - |
| New endpoint (`roles.view`): the caller's `rank`, `highestRoles` (id and name), `canManageRoles`, `newRoleRankRange`, `tenantRankCeiling`. The rank combines platform and tenant roles today and will be split per scope, so do not treat it as a tenant rank | `GET /api/v1/admin/roles/authority` | Additive | - |
| New endpoint (`users.view`, 404 for an unknown user): what the caller may do with the user's roles and account. `relation` (`Self`, `CallerOutranks`, `SameRank`, `TargetOutranks`), `callerRank`, `targetRank`, `callerHighestRoles` and `targetHighestRoles` (the roles each holds at their rank, id and name, sorted by name; several on a tie), `canManage`, `canAssignRoles`, `canManageTwoFactor`, `canViewAuditTrail`, `currentRoles` (`canRemove`, `lockReason`) and `assignableRoles` (`canAssign`, `lockReason`, `missingPermissions`; empty without `users.assign_roles`, `missingPermissions` empty without `roles.view`). Roles ordered by rank descending, then name (ordinal); both ranks combine platform and tenant roles today. Use it instead of comparing ranks client-side | `GET /api/v1/admin/users/{id}/role-assignment` | Additive | - |
| Assignment `lockReason`: `AssignRolesNotHeld`, `SelfAssignment`, `TargetNotOutranked`, `RankAboveCaller`, `RankEqualsCaller`, `PermissionsNotHeld`, `EmailNotVerified`, `null` when allowed (a removal never reports the last two). Open set, like `relation`: treat an unknown reason as locked and an unknown relation as not outranking. Removing the last platform operator still fails only on the mutation; the original name routes remain available | same | Additive | `admin_last_role_holder` (mutation only) |
| New endpoints: move a role relative to others instead of picking a rank. `GET .../placements` (`roles.view`, 404 for an unknown role) lists options highest first: `Above` the top level, `SameAs` and `Below` each level (roles sharing a rank), `NoAuthority` (rank 0) last; each has `anchorRoleId`/`anchorRoleName`, `placement`, `canPlace`, `lockReason`, `isCurrent`, `respacedRoleCount` (a platform role has none). `PUT .../position` (`roles.manage`, rate limited) takes `{ anchorRoleId, placement }` (`anchorRoleId` null or absent only for `NoAuthority`) and returns `{ rank, respacedRoleIds }`. The server picks the rank and, when no rank is free, shifts other roles you manage (down first, then up) without reordering them. Moving to the current place changes nothing | `GET /api/v1/admin/roles/{id}/placements`, `PUT /api/v1/admin/roles/{id}/position` | Additive | - |
| Move errors: unknown role; invalid body or self anchor; anchor missing or a platform role; no room; roles kept changing (nothing changed, refetch and retry); plus the rank-update codes | `PUT /api/v1/admin/roles/{id}/position` | New errors | `roles_role_not_found`, 404; `validation_failed`, 400; `roles_position_anchor_not_found`, 400; `roles_position_no_room`, 400; `roles_position_conflict`, 400; `roles_system_role_rank_cannot_be_changed`, `roles_rank_insufficient`, `roles_rank_out_of_range`, `roles_rank_requires_verified_holders`, 400; `roles_target_permissions_unheld`, 403 |
| Placement `lockReason`: `RolesManageNotHeld`, `SystemRoleFixed`, `RankAtOrAboveCaller`, `PermissionsNotHeld`, `CurrentPosition`, `AtOrAboveCallerRank`, `HoldersNotVerified`, `NoRoom`. Open set: treat an unknown value as locked | `GET /api/v1/admin/roles/{id}/placements` | Additive | - |
| Ordered by rank, highest first, then name (ordinal); was database order | `GET /api/v1/admin/roles` | Value change | - |
| Assign or remove a role using its stable ID from the assignment read model. Deploy the API before the role editor. Both operations require `users.assign_roles`, accept no body and return 204. Repeated assignment or removal retains the existing 400 error. | `PUT` and `DELETE /api/v1/admin/users/{id}/role-assignments/{roleId}` | Additive | `admin_role_not_found` (404 for an unknown ID) |
| Match roles by `id`, never by name: role names will be able to repeat across tenants | Role responses | Rule | - |
| Only effective permissions are listed (no platform permissions on tenant roles, no unknown values or stored `*`); `grantsAllPermissions` is `true` only for the platform operator role | Role responses, access tokens, `/users/me` | Value change | - |
| Job actions `AdminTriggerJob`, `AdminPauseJob`, `AdminResumeJob`, `AdminRemoveJob`, `AdminRestoreJobs`, with `authorityScope: "platform"` (now on OAuth provider events too). `AdminUpdateRole` records `rank` and `previousRank` on a rank change, `AdminCreateRole` records a non-zero `rank`. A role move audits every changed role as `AdminUpdateRole`; the moved role adds `anchorRoleId`, `placement` and `respacedRoleIds`, each shifted role `respacedFor` | Audit events | Additive | - |
| Role events record the acting user (so they show in that user's trail) and the role name under `role` (creation used `roleName`) | Audit events | Value change | - |

<!-- {INIT_END} -->

Back to the [README](../README.md) / [docs index](../README.md#documentation).
