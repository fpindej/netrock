# Multitenancy

> Back to [README](../README.md) · Related: [Security](security.md#multitenancy-seam) · [Architecture](architecture.md)

NETrock runs as a single tenant, with an authority model already prepared for multitenancy. This page records the direction, what is in place, how to upgrade an existing project, and what comes next. The rules that hold today are in [Security](security.md#multitenancy-seam).

## Direction

| Topic | Decision |
|---|---|
| Isolation | One shared database. Tenant-owned rows get a `TenantId` column, filtered by EF Core named query filters |
| Identity | One global account per person, with a membership in each tenant it belongs to. Roles are assigned on the membership |
| Platform operator | The seeded `Superuser` role: platform scope, grants all permissions, sits outside every tenant, and acts inside one only through an explicit, audited elevation |
| Everything else | Tenant scope: the `Admin` and `User` roles, every custom role, and the user and role permissions |

Role and permission scopes and the platform operator exist today. Tenants, memberships and `TenantId` do not: until they land, NETrock behaves as a single tenant.

## What Is in Place

- **Role authority by role id** - access tokens, `/users/me`, the hierarchy checks, the escalation guard and role management read a user's roles, rank and permissions from `IRoleAuthorityResolver`, in a `TenantScope`. It matches role assignments to roles by id, never by name, so a role that shares its name with another, as per-tenant roles will, never contributes permissions the user was not assigned. Requests run in `SingleTenant` and recurring jobs in `System`; any other scope resolves no authority.
- **Platform operator lockout guard** - `IPlatformOperatorGuard` keeps at least one platform operator. Self-delete, admin delete and role removal check it before and after the change inside one serializable transaction, so two concurrent requests cannot remove the last two operators. The error codes keep their shipped `superuser` names. Seeding, the way to add or restore an operator, now also gives the configured role to an existing account that lacks it, when that account's email is confirmed.
- **Role and audit-trail authority** - managing a role requires outranking it and holding every permission it grants, and the admin view of a user's audit trail is limited to your own trail and to users you outrank. Role changes are audited with the acting user. The role editor and the audit trail card follow the server's decision.
- **Audited platform actions** - triggering, pausing, resuming, removing and restoring recurring jobs are audited with the acting user and `authorityScope: "platform"` in the metadata, which OAuth provider changes now carry too.
- **Role and permission scope** - every role is `Tenant` or `Platform`, and every permission category declares its scope (`jobs.*` and `oauth_providers.*` are platform). Only a platform role that grants all permissions, the Superuser, is the platform operator and receives the wildcard. A tenant role never grants a platform permission: the API rejects it, every reader ignores it, and startup revokes it. The role editor hides platform permissions on tenant roles and badges platform roles.
- **Admin navigation** - the sidebar and the command palette group admin pages into Administration (users, roles) and Platform (jobs, OAuth providers), from one route registry that gives each page the backend `RoleScope` of the permission that gates it. That scope picks the page's section, and a frontend test checks it against `AppPermissions.cs`. The frontend permission check is an exact match, because `/users/me` never returns the wildcard.
- **Rankable custom roles** - the built-in ranks are gapped (`User` 100, `Admin` 200, `Superuser` 300), and an admin can give a custom role a rank when creating or editing it, so a staff role such as "Support" can outrank plain users, manage them and read their audit trail without reaching `Admin`. A tenant role's rank stays at least 0 and below the lowest platform role rank: the API rejects anything else, and startup stops while a stored tenant role is outside that range. The rank must be below the caller's own, and a built-in role's rank is fixed by its definition. Rank is read from the database on every request, so changing it signs nobody out.
- **Actor tags on logs** - request logs carry `ActorScope` (`user` or `anonymous`) and, for an authenticated caller, `UserId`; recurring job logs carry `ActorScope` `system`. No email or username is logged. The tenant id joins these tags once tenants exist.

## Upgrading an Existing Project

This section is the upgrade note for these changes, for projects created from v1.3.0 or from a later commit before them; NETrock's [release notes](https://github.com/fpindej/netrock/releases) cover the rest of the release. A project created from v1.2.1 or earlier must first adopt the data-driven role model that v1.3.0 introduced (`RoleDefinition` entries in `AppRoles.Definitions` and the `Rank`, `IsSystem` and `GrantsAllPermissions` role metadata); this note does not cover that step. A project created after these changes needs none of it, because its initial migration already contains the new column.

### Your Own Code

Backend:

- Add `Scope:` to every `RoleDefinition` you added to `AppRoles.Definitions`, usually `RoleScope.Tenant`. A definition that grants all permissions must be a platform-scope system role with the highest rank. Startup validation names any definition that breaks a scope rule.
- The built-in ranks moved from `Superuser` 3, `Admin` 2 and `User` 1 to 300, 200 and 100. Move the rank of every `RoleDefinition` you added onto the same scale (multiply it by 100), or it falls below `User`. A tenant definition must stay below the lowest platform rank (300). Replace any rank number your own code compares against, such as `rank >= 2`, with the new value.
- Mark every permission class you added to `AppPermissions` with `[PermissionScope]`, usually `[PermissionScope(RoleScope.Tenant)]`. Without it the API fails to start. Choose `RoleScope.Platform` only for permissions that no tenant role should hold: listing one in a tenant role's `DefaultPermissions` stops startup, the next start revokes it from every tenant role (step 3 below), and the role editor hides it on tenant roles.
- If your code calls them: `IRoleManagementService` role detail, create, update and delete, `IAdminService.GetRolesAsync` (which now returns the roles ordered by rank, highest first, then by name with ordinal comparison) and the `IJobManagementService` mutations take the caller's user id; `IRoleManagementService` gains `GetCallerAuthorityAsync`, which any implementation of the interface, such as a test fake or a decorator, must add; `IUserService.GetUserRolesAsync` is removed; the `RoleDefinition`, `PermissionDefinition`, `AdminRoleOutput`, `RoleDetailOutput`, `PermissionGroupOutput`, `CreateRoleInput` and `UpdateRoleInput` records gained parameters (`CreateRoleInput` and `UpdateRoleInput` take the rank, `null` on update keeps it).
- If your code references them: `ErrorMessages.User.LastSuperuserCannotDelete` and `ErrorMessages.Admin.LastSuperuserCannotDelete` are renamed to `LastPlatformOperatorCannotDelete`, and `ErrorMessages.Roles.SuperuserPermissionsFixed` to `PlatformOperatorPermissionsFixed`. Their wire codes are unchanged.
- Target audit events about a user account with `targetEntityType: AuditTargetTypes.User` (`"User"`, which the template has always written). The user audit trail, in the admin view and `/users/me/audit`, now matches targeted events only of that type, so an event written with another type or none, such as `nameof(ApplicationUser)`, `"user"` or a `targetEntityId` alone, no longer appears in the target user's trail. Events already stored with another type or none stay hidden there until their `TargetEntityType` is set to `User`.

Frontend:

- Give every admin page you added to `adminRoutes` in `$lib/config/routes.ts` a `scope`, typed as the generated `RoleScope`: `'Tenant'` lists the page in the Administration section, `'Platform'` in the Platform section. Set it to the scope that the permission gating the page declares with `[PermissionScope]`, which `routes.test.ts` checks (see Tests). Add the page's label and icon to `adminPageNav` in `$lib/components/layout/admin-nav.ts`. `pnpm run check` fails until the page has a `scope` and an `adminPageNav` entry.
- Remove the admin entries you added by hand to `AppSidebar.svelte` and `CommandPalette.svelte`: both now list admin pages through `getAdminSections` and `adminPageNav`, keyed by `AdminRouteKey`, so a hand-written entry would show twice. `$lib/config` no longer exports the `AdminRoute` type that the earlier versions of both imported.
- Test fixtures and any code of yours that build role ranks by hand (the template's `roles.test.ts` did, with 3, 2 and 1) need the new values: 300, 200 and 100.
- `hasPermission` in `$lib/utils/permissions.ts` is an exact match: a literal `*` grants nothing. `/users/me` already lists every permission of the platform operator role, so only `User` objects you build yourself change, such as test fixtures: give a superuser fixture the full permission list, as the template's admin layout test does.

Tests:

- `audit.test.ts` (frontend) reads `AuditActions.cs` and fails for any action without a label in `$lib/utils/audit.ts` and an `audit_action_*` key in the `en` and `cs` `audit.json` (import any locale you added in the test). Add both for the audit actions you added.
- `routes.test.ts` (frontend) parses `AppPermissions.cs` and fails when an `adminRoutes` page's `scope` differs from the `[PermissionScope]` of the permission that gates it. It also pins the sections a user with every permission sees: add the pages you registered in `adminRoutes` to its expected sections.
- Both frontend tests above read a backend file, so the template's CI `frontend` paths filter in `.github/workflows/ci.yml` also matches `src/backend/<YourProject>.Application/Features/Audit/AuditActions.cs` and `src/backend/<YourProject>.Application/Identity/Constants/AppPermissions.cs`, and its CLAUDE.md says to run the frontend checks when `AuditActions.cs` or `AppPermissions.cs` changes. Add the same to your workflow and your CLAUDE.md, or a backend-only change to either file skips the frontend tests that read it.
- `AppPermissionsTests` (Unit) pins the exact list of platform permissions. Add the permissions of any class you marked `Platform`.
- `AppRolesTests` (Unit) pins `Superuser` as the only platform role definition and the exact set of definition ranks (100, 200, 300). Update it for any definition you mark `Platform`, and add the rank of every definition you added to the expected ranks.
- `RoleClaimReaderTests` (Architecture) fails on any method that reads stored role claims raw unless the test lists it: a reader must apply `RolePermissionPolicy.Effective` and join `FilteringReaders`, and a method that only replaces, adds or revokes claims must join `Writers`.
- `BootstrapLoggerTests` (Architecture) fails when any type in Infrastructure or WebApi other than `Program` uses the static Serilog `Log`, the console-only bootstrap logger, as the template's seeder did before these changes. Log through `ILogger<T>` or the DI `Serilog.ILogger` instead; a seeding step you added to `InitializeDatabaseAsync` can take the logger it passes to the built-in steps.

### Database and First Start

Add a migration for the new `auth.Roles.Scope` column and apply it before the new version starts. Development applies migrations at startup; elsewhere, apply it the way you apply your other migrations. Existing rows get `Tenant`. The same migration also adds a comment to the existing `auth.Roles.Rank` column; that part changes no data, and the rank column itself is not new.

```bash
dotnet ef migrations add AddRoleScope \
  --project src/backend/<YourProject>.Infrastructure \
  --startup-project src/backend/<YourProject>.WebApi \
  --output-dir Persistence/Migrations
```

No manual SQL is needed. On the first start the seeder:

1. Converges `Superuser`, and any existing role whose definition you marked `Platform`, to `Platform` scope and rotates their holders' security stamps.
2. Converges the built-in ranks from 3, 2 and 1 to `Superuser` 300, `Admin` 200 and `User` 100. Custom roles keep their stored rank, 0 until an admin sets one. Rank is read from the database on every request and is in no token, so this rotates no security stamps and signs nobody out.
3. Revokes platform permissions (`jobs.*`, `oauth_providers.*` and those of any class you marked `Platform`) from every tenant role that holds them (`Admin`, `User` or a custom role) and rotates those roles' holders' stamps. For each role it records one `SystemRevokePlatformPermissions` row in the `audit.AuditEvents` table and logs one Warning with the role id and the revoked permissions. The rows have no actor and target a role, so no API endpoint returns them: query the table to see them. The Warning goes through the configured Serilog logger, so it follows `Serilog:MinimumLevel` and is written to the console and exported to OpenTelemetry.

Each user affected by step 1 or 3 has their access token rejected once with a 401 (`auth_not_authenticated`). Refresh tokens keep working, so the client refreshes and the next access token carries the new permissions; the bundled frontend does this silently. Users whose roles did not change notice nothing, and later starts change nothing.

Startup stops with a message naming the roles in three cases, which the steps above never cause and which need a manual fix in the database:

- A role stores a `Scope` other than exactly `Tenant` or `Platform`: set it to `Tenant`, and the seeder converges the built-in roles to their defined scope.
- A tenant role stores a negative rank, or one at or above the lowest platform role rank (300). Every role in `AppRoles.Definitions`, your own included, is already converged by then, and startup rejects a definition with a negative rank or one at or above a platform rank earlier, so it is a custom role: set its stored rank between 0 and 299.
- A tenant role has `GrantsAllPermissions` set (the built-in roles are already converged by then, so it is a role outside `AppRoles.Definitions`): clear the flag or delete the role.

### Operations

- `Seed:Users` assigns the configured role to an existing account that lacks it when the account's email is confirmed, on every start. Remove the seed variables once the accounts exist (see [Before You Ship](before-you-ship.md)).
- Request-completion log events go through the configured Serilog logger: they follow `Serilog:MinimumLevel` (health probe requests included), are exported to OpenTelemetry with `UserId` and `ActorScope`, and keep the query string out of `RequestPath`. The completion event of a request that failed with an unhandled exception also carries the exception, next to the existing error log.
- Database initialization (migrations in Development, role and user seeding) logs through the configured Serilog logger too, instead of the console-only bootstrap logger. Its events, the revocation Warnings included, follow `Serilog:MinimumLevel` and are exported to OpenTelemetry besides the console. With the shipped levels the same events are logged as before; a `Warning` minimum level now drops its Information events, such as `Seed: created role` and `Seed: created user`. Like every event of the configured logger, the request-completion events above included, each is printed to the console once, in Serilog's format: `Program.cs` clears the default .NET logger providers, so the .NET console logger no longer prints a second copy in its own format, and the .NET debug and EventSource providers no longer receive the events either. Tooling that parsed the .NET console format reads Serilog's lines instead. The Warning for a `Seed:Users` entry with an invalid role names the entry's index and the valid roles, no longer the configured value. When startup stops, as in the three cases under Database and First Start, `Program.cs` still logs the exception that stopped it only to the console.

### API Consumers

- Additive: `scope` (`"Tenant"` or `"Platform"`) on `AdminRoleResponse`, `RoleDetailResponse` and `PermissionGroupResponse`, and `canManage` and `canEditDescription` on `RoleDetailResponse`.
- Value change: `rank` in `GET /api/v1/admin/roles` and `GET /api/v1/admin/roles/{id}` is now 300, 200 and 100 for `Superuser`, `Admin` and `User` (was 3, 2 and 1). Custom roles stay 0 until an admin sets a rank. Compare ranks with each other, never with fixed numbers.
- Additive: an optional `rank` on `POST /api/v1/admin/roles` (default 0) and on `PUT /api/v1/admin/roles/{id}` (`null` keeps the rank; a `PUT` with only `rank` is valid). A rank must be at least 0 (`validation_failed` otherwise), below the lowest platform role rank (`roles_rank_out_of_range`, 400) and, unless it is 0 on create, below the caller's own rank (`roles_rank_insufficient`, 400). A built-in role's rank cannot be changed (`roles_system_role_rank_cannot_be_changed`, 400); sending its current rank back is accepted. A rank change is always checked against the role's current rank: the description-only exemption for a role you hold does not cover it. The `AdminUpdateRole` audit event records `rank` and `previousRank` when the rank changed, and `AdminCreateRole` records `rank` when it is not 0.
- Assigning a custom role with a rank above 0 requires the user's email to be verified (`admin_email_verification_required`), as for the built-in roles. Raising a role's rank above 0 likewise fails while a user holding it has an unverified email (`roles_rank_requires_verified_holders`, 400); lowering a rank is never blocked.
- Role update, delete and set-permissions can return `roles_rank_insufficient` (400) and `roles_target_permissions_unheld` (403). Set-permissions can also return `roles_platform_permission_not_assignable` (400) and `roles_permissions_update_conflict` (400, nothing changed, retry).
- `GET /api/v1/admin/users/{id}/audit` returns 404 for an unknown or deleted user and 403 `admin_hierarchy_insufficient` when the caller does not outrank the user, except on their own trail. Both used to be 200.
- Additive: what the caller may do with each role. `GET /api/v1/admin/roles` items gain `canManage`, `canEditDescription`, `heldByCaller`, `lockReason` and `missingPermissions`; `GET /api/v1/admin/roles/{id}` gains `heldByCaller`, `lockReason`, `missingPermissions`, `rankRange` (`{ min, max, limitedByCeiling }`, `null` when the rank cannot be changed), `hasUnverifiedHolders` (`null` when not evaluated) and `grantablePermissions`. Use these flags instead of re-deriving the authority rules on the client.
- `lockReason` is `RankAboveCaller`, `RankEqualsCaller`, `PermissionsNotHeld` or `RolesManageNotHeld` (`null` when `canManage`). It is an open set: later versions may add values, so treat a value you do not know as locked. The OpenAPI spec lists the values as a closed enum, so a generated client may need regenerating when one is added.
- New: `GET /api/v1/admin/roles/authority` (`roles.view`) returns the caller's `rank`, the roles they hold at that rank (`highestRoles`, by id and name), `canManageRoles`, `newRoleRankRange` and `tenantRankCeiling`. The rank combines platform and tenant roles today; a multi-tenant version reports them separately, so do not treat it as a tenant rank.
- Value change: `GET /api/v1/admin/roles` is now ordered by rank, highest first, then by name (ordinal comparison); it used to come in database order.
- Match roles by `id`, never by name: every new response carries role ids, and role names will be able to repeat across tenants.
- Role responses, access tokens and `/users/me` list only effective permissions: platform permissions on tenant roles and unknown stored values, a stored `*` included, are left out. `grantsAllPermissions` is `true` only for the platform operator role.
- Job actions are now audited, as five new actions (`AdminTriggerJob`, `AdminPauseJob`, `AdminResumeJob`, `AdminRemoveJob`, `AdminRestoreJobs`) with `authorityScope: "platform"` in the metadata, which OAuth provider events now carry too. Role events record the acting user, so they show in that user's trail, with the role name under `role` (role creation used `roleName`).

## Roadmap

Roughly in dependency order:

1. **Membership entity** - a user's membership in a tenant, carrying the roles assigned there.
2. **Tenant claim** - the active tenant, chosen at sign-in or with a tenant switcher, is stored on the refresh token, so a refresh issues a token for the same tenant.
3. **Request tenant scope** - `ITenantContext` defaults to `Unresolved` instead of `SingleTenant`, and request middleware sets the scope from the token, so code that runs without a scope resolves no authority. `IRoleAuthorityResolver` then filters membership roles by that tenant and stays the only place that resolves authority from them.
4. **Membership-scoped user administration** - ships with the request tenant scope. Accounts stay global, and a user without a membership in the active tenant resolves no roles there (rank 0), so every tenant admin would outrank them. The user list and every per-user admin action must then require a membership in the active tenant, and audit events need the tenant so the admin audit trail can filter by it. The roles in admin user responses, read straight from role assignments, must leave out the user's roles in other tenants. Account-wide actions (deleting, locking, verifying the email, sending a password reset, disabling 2FA) affect the account in every tenant, so each needs a decision: platform-only, or replaced by a membership-level action such as suspending or removing the membership.
5. **Tenant-scoped role administration** - each custom role belongs to one tenant, and `Admin` and `User` become templates shared by every tenant. A custom role's rank keeps today's range, below every platform role, and orders it among the tenant's roles and the shared ones. Role list, detail, create, update, delete, set-permissions and the name uniqueness check are limited to the active tenant's roles and the shared ones, and the role authority rule also requires a custom role to belong to the active tenant. The holder counts in the role list and role detail include only the active tenant's holders, so a shared role does not reveal its use in other tenants. Editing the permission sets of the shared roles becomes platform-only, enforcing the classification that [Security](security.md#multitenancy-seam) documents today.
6. **Per-tenant cache keys** - the cached current user (`user:{id}`) holds roles and permissions, so its key gets the tenant once permissions vary by tenant, and evictions that pass only a user id clear every tenant's entry.
7. **Id-based role routes** - role assignment and removal address roles by name, which becomes ambiguous once tenants have their own roles.
8. **`TenantId` and EF Core named query filters** on tenant-owned data. Watch `BaseEntityRepository.RestoreAsync`: its `IgnoreQueryFilters()` would drop the tenant filter along with the soft-delete filter, so it must ignore only the soft-delete filter, by name.
9. **Hangfire scope propagation** - enqueued (non-recurring) work, such as email delivery, carries the enqueuer's scope into the job, and an unresolved scope denies. Today it runs in the default `SingleTenant` scope, and its logs carry no actor tag.
10. **Per-tenant owner guard** - every tenant keeps an owner, a policy separate from the platform operator guard. Deleting an account checks the owner guard in every tenant the account belongs to.
11. **`UserAuthority` split per scope** - separate platform and tenant ranks and permission sets, with the combined values kept for existing consumers.
12. **Audited operator elevation** - an explicit, audited "acting in tenant X" step before an operator's wildcard, a platform rank, or a tenant-scope permission granted to any other platform role applies inside a tenant.
