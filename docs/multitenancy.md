# Multitenancy

> **Covers:** tenancy status, direction, roadmap, and the upgrade note for the authority changes. **Read this if:** you add entities or permissions, plan multi-tenant work, track epic #590, or upgrade a project made from v1.3.0.

Issue numbers in this document (such as #590) refer to the NETrock template's issue tracker.

**TL;DR**
- Status: single tenant today.
- Built: role and permission scopes, the authority resolver and tenant scope seam, the platform operator (Superuser) and its lockout guard.
- Planned: tenants, memberships and `TenantId` under epic #590 (sub-issues #591 to #602, all open).
- Upgrading a project made from v1.3.0? See [Upgrading an Existing Project](#upgrading-an-existing-project).

**Building features today:** `TenantId` does not exist yet (#598), so entities have no tenant column. Every new permission class needs `[PermissionScope]` (usually `RoleScope.Tenant`) or the API does not start; see [Role and permission scope](security.md#role-and-permission-scope) and the [`/add-permission`](../.claude/skills/add-permission/SKILL.md) skill.

What is built today and what is planned under epic #590 (dashed = planned).

```mermaid
flowchart LR
    subgraph built["Built today (single tenant)"]
        direction TB
        B1["Role and permission scopes"]
        B2["Authority resolver + TenantScope"]
        B3["Superuser platform operator<br/>+ lockout guard"]
        B4["Audited platform actions<br/>+ actor tags on logs"]
        B1 ~~~ B2 ~~~ B3 ~~~ B4
    end
    subgraph next["Planned: epic #590, roughly in order"]
        direction TB
        P1["#591 to #593: membership,<br/>tenant claim, request scope"]
        P2["#594 to #597: tenant-scoped admin,<br/>cache keys, role routes by id"]
        P3["#598: TenantId<br/>+ EF Core query filters"]
        P4["#599 to #602: job scope, owner guard,<br/>authority split, operator elevation"]
        P1 -->|then| P2 -->|then| P3 -->|then| P4
    end
    built -->|"foundation for"| next
    classDef planned stroke-dasharray: 5 5
    class P1,P2,P3,P4 planned
```

Details: [What Is in Place](#what-is-in-place) and the [Roadmap](#roadmap). The planned order is approximate, not a strict dependency chain.

## Direction

| Topic | Decision |
|---|---|
| Isolation | One shared database. Tenant-owned rows get a `TenantId` column, filtered by EF Core named query filters |
| Identity | One global account per person, with a membership in each tenant it belongs to. Roles are assigned on the membership |
| Platform operator | The seeded `Superuser` role: platform scope, grants all permissions, sits outside every tenant. Acting inside a tenant only through an explicit, audited elevation is planned (#602) |
| Everything else | Tenant scope: the `Admin` and `User` roles, every custom role, and the user and role permissions |

## What Is in Place

The rules that hold across these pieces are in [Security: Multitenancy seam](security.md#multitenancy-seam).

| Capability | Where | What it does today |
|---|---|---|
| Role authority by role id | `IRoleAuthorityResolver`, `TenantScope` | Gives tokens, `/users/me` and every authority check a user's roles, rank and permissions, matched by role id, never by name. Requests run in `SingleTenant`, recurring jobs in `System` |
| Platform operator lockout guard | `IPlatformOperatorGuard` | Self-delete, admin delete and role removal never remove the last platform operator, even under concurrent requests |
| Role and audit-trail authority | `RoleManagementService`, `AdminService` | Managing a role requires outranking it and holding every permission it grants; the admin audit-trail view covers you and users you outrank |
| Audited platform actions | `JobManagementService`, `ProviderConfigService` | Recurring job actions and OAuth provider changes are audited with the actor and `authorityScope: "platform"` |
| Role and permission scope | `RoleScope`, `[PermissionScope]` | Every role and permission category is `Tenant` or `Platform` (`jobs.*`, `oauth_providers.*`, `audit.*` and `assistant_settings.*` are platform); a tenant role never grants a platform permission |
| Admin navigation split | `adminRoutes` in `#lib/config/routes.ts` | Administration (users, roles) and Platform (jobs, OAuth providers, audit log) sections, by the scope of each page's gating permission |
| Rankable custom roles | `RoleRankRules`, `RoleManagementService` | An admin can place a custom role below their own level and every platform role, such as a "Support" role above `User` but below `Admin` |
| Actor tags on logs | Request and recurring job logs | `ActorScope` (`user`, `anonymous` or `system`) and, when authenticated, `UserId`, never an email or username; the tenant id joins them later ([PII Compliance](security.md#pii-compliance)) |

## Roadmap

Epic #590, roughly in dependency order:

| # | Item | Issue | Notes |
|---|---|---|---|
| 1 | Membership entity | #591 | A user's membership in a tenant, carrying the roles assigned there |
| 2 | Tenant claim | #592 | The active tenant (chosen at sign-in or with a switcher) is stored on the refresh token, so a refresh keeps it |
| 3 | Request tenant scope | #593 | `ITenantContext` defaults to `Unresolved`, not `SingleTenant`; middleware sets the scope from the token, so unscoped code resolves no authority. `IRoleAuthorityResolver` filters membership roles by tenant and stays the only authority source |
| 4 | Membership-scoped user administration | #594 | Ships with item 3 (notes below) |
| 5 | Tenant-scoped role administration | #595 | Each custom role belongs to one tenant; `Admin` and `User` become templates shared by every tenant (notes below) |
| 6 | Per-tenant cache keys | #596 | The cached current user (`user:{id}`) key gets the tenant; evictions by user id alone clear every tenant's entry |
| 7 | Id-based role routes | #597 | Role assignment and removal use role names, which become ambiguous with per-tenant roles |
| 8 | `TenantId` and EF Core named query filters | #598 | On tenant-owned data. `BaseEntityRepository.RestoreAsync` calls `IgnoreQueryFilters()`, which would also drop the tenant filter; it must ignore only the soft-delete filter, by name |
| 9 | Hangfire scope propagation | #599 | Enqueued work (such as email delivery) carries the enqueuer's scope; an unresolved scope denies. Today it runs in `SingleTenant` with no actor tag |
| 10 | Per-tenant owner guard | #600 | Every tenant keeps an owner, separate from the platform operator guard; deleting an account checks every tenant it belongs to |
| 11 | `UserAuthority` split per scope | #601 | Separate platform and tenant ranks and permission sets; combined values stay for existing consumers |
| 12 | Audited operator elevation | #602 | An explicit, audited "acting in tenant X" step before platform authority applies inside a tenant (notes below) |

**Assistant.** The help assistant answers only in the `SingleTenant` request scope and refuses any other scope before calling the provider. When tenants arrive, a per-tenant on/off setting and quota sit beneath `Assistant__Enabled` and the platform switch (`assistant_settings.manage`): either outer gate off means off for every tenant, a tenant setting can only narrow access, and `assistant.use` stays a tenant-scope permission granted on the membership's roles. Keep the platform switch and deployment counter global. Connection tests currently require the single-tenant scope and consume the operator’s quota. Define a platform test budget before allowing them outside that scope. Before enabling tenant requests, key subordinate settings, credentials and counters by the trusted tenant and membership (#598). Apply future plan limits inside the same reservation as the user and deployment checks. Entitlements can narrow these gates and never grant permission. No billing is implemented.

<details>
<summary>Design notes for items 4, 5 and 12</summary>

**4.** A user without a membership in the active tenant resolves no roles there, so every tenant admin would outrank them. The user list and every per-user admin action must require a membership; audit events need the tenant so the trail can filter by it; admin user responses must leave out roles in other tenants. Account-wide actions (delete, lock, verify email, password reset, disable 2FA) affect every tenant, so each needs a decision: platform-only, or replaced by a membership-level action such as suspending or removing the membership.

**5.** A custom role's rank keeps today's range and orders it among the tenant's roles and the shared ones. Role list, detail, create, update, delete, set-permissions, move (placements and position) and the name uniqueness check cover only the active tenant's roles and the shared ones, and the role authority rule requires a custom role to belong to the active tenant. Holder counts and the unverified-holder check of a rank change include only the active tenant. Editing the shared `Admin` and `User` permission sets becomes platform-only, enforcing what [Security](security.md#multitenancy-seam) documents today.

**12.** The elevation also applies to holders of other platform roles before their rank or tenant-scope permissions apply in a tenant. The wildcard check belongs in `PermissionEvaluator`, the platform rank and permission check in the resolver (which still sees which role grants a permission), never in individual services.

</details>

## Upgrading an Existing Project

Deep reference for projects created from v1.3.0, or a later commit before these changes. Newer projects need none of it: their initial migration already has the new column. Projects older than the data-driven role model (`RoleDefinition` entries in `AppRoles.Definitions`, `Rank`, `IsSystem` and `GrantsAllPermissions` metadata) must adopt that model first.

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

### Database and First Start

Add a migration for the new `auth.Roles.Scope` column (existing rows get `Tenant`) and apply it before the new version starts; Development applies it at startup. It also adds a comment to `auth.Roles.Rank`, changing no data.

```bash
dotnet ef migrations add AddRoleScope \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

**First-start steps.** No manual SQL is needed. On the first start the seeder:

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
| Assignment `lockReason`: `AssignRolesNotHeld`, `SelfAssignment`, `TargetNotOutranked`, `RankAboveCaller`, `RankEqualsCaller`, `PermissionsNotHeld`, `EmailNotVerified`, `null` when allowed (a removal never reports the last two). Open set, like `relation`: treat an unknown reason as locked and an unknown relation as not outranking. Removing the last platform operator still fails only on the mutation; the assign and remove endpoints are unchanged | same | Additive | `admin_last_role_holder` (mutation only) |
| New endpoints: move a role relative to others instead of picking a rank. `GET .../placements` (`roles.view`, 404 for an unknown role) lists options highest first: `Above` the top level, `SameAs` and `Below` each level (roles sharing a rank), `NoAuthority` (rank 0) last; each has `anchorRoleId`/`anchorRoleName`, `placement`, `canPlace`, `lockReason`, `isCurrent`, `respacedRoleCount` (a platform role has none). `PUT .../position` (`roles.manage`, rate limited) takes `{ anchorRoleId, placement }` (`anchorRoleId` null or absent only for `NoAuthority`) and returns `{ rank, respacedRoleIds }`. The server picks the rank and, when no rank is free, shifts other roles you manage (down first, then up) without reordering them. Moving to the current place changes nothing | `GET /api/v1/admin/roles/{id}/placements`, `PUT /api/v1/admin/roles/{id}/position` | Additive | - |
| Move errors: unknown role; invalid body or self anchor; anchor missing or a platform role; no room; roles kept changing (nothing changed, refetch and retry); plus the rank-update codes | `PUT /api/v1/admin/roles/{id}/position` | New errors | `roles_role_not_found`, 404; `validation_failed`, 400; `roles_position_anchor_not_found`, 400; `roles_position_no_room`, 400; `roles_position_conflict`, 400; `roles_system_role_rank_cannot_be_changed`, `roles_rank_insufficient`, `roles_rank_out_of_range`, `roles_rank_requires_verified_holders`, 400; `roles_target_permissions_unheld`, 403 |
| Placement `lockReason`: `RolesManageNotHeld`, `SystemRoleFixed`, `RankAtOrAboveCaller`, `PermissionsNotHeld`, `CurrentPosition`, `AtOrAboveCallerRank`, `HoldersNotVerified`, `NoRoom`. Open set: treat an unknown value as locked | `GET /api/v1/admin/roles/{id}/placements` | Additive | - |
| Ordered by rank, highest first, then name (ordinal); was database order | `GET /api/v1/admin/roles` | Value change | - |
| Match roles by `id`, never by name: role names will be able to repeat across tenants | Role responses | Rule | - |
| Only effective permissions are listed (no platform permissions on tenant roles, no unknown values or stored `*`); `grantsAllPermissions` is `true` only for the platform operator role | Role responses, access tokens, `/users/me` | Value change | - |
| Job actions `AdminTriggerJob`, `AdminPauseJob`, `AdminResumeJob`, `AdminRemoveJob`, `AdminRestoreJobs`, with `authorityScope: "platform"` (now on OAuth provider events too). `AdminUpdateRole` records `rank` and `previousRank` on a rank change, `AdminCreateRole` records a non-zero `rank`. A role move audits every changed role as `AdminUpdateRole`; the moved role adds `anchorRoleId`, `placement` and `respacedRoleIds`, each shifted role `respacedFor` | Audit events | Additive | - |
| Role events record the acting user (so they show in that user's trail) and the role name under `role` (creation used `roleName`) | Audit events | Value change | - |

Back to the [README](../README.md) / [docs index](../README.md#documentation).
