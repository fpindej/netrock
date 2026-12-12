# Multitenancy Preparation

**Date**: 2026-12-12
**Scope**: A 9-PR stack that prepares NETrock for multitenancy while it stays single-tenant: role authority behind one resolver, a platform-operator lockout guard, role and audit-trail authority fixes, audited platform job actions, role and permission scope, a split admin navigation, actor tags on logs, the documentation, and gapped role ranks with rankable custom roles.

## Summary

The seeded Superuser is now the platform operator, the only `Platform` role, and `Admin`, `User` and custom roles are `Tenant` roles. Every authority decision goes through one resolver, one evaluator and a few guards, so a tenancy layer can scope authority without touching their callers. Along the way the stack closed existing gaps: role CRUD authority, the admin audit-trail read, platform permissions on tenant roles and unaudited job actions. It also made custom roles rankable, so a staff role can outrank plain users.

## Changes Made

| PR | Change | Reason |
|----|--------|--------|
| PR1 #572 `refactor/role-authority-resolver` | `IRoleAuthorityResolver` resolves roles, rank and permissions by role id in a `TenantScope`; `ITenantContext` (requests `SingleTenant`, recurring jobs `System`) | One authority seam, matched by id so per-tenant role names cannot collide |
| PR2 #573 `refactor/platform-operator-guard` | `IPlatformOperatorGuard` checks the last-operator invariant before and after the change in one serializable transaction; renamed constants keep their wire codes; seeding promotes an existing account only when its email is confirmed | One lockout rule for three call sites; shipped codes are a contract; anyone can register the seed email unconfirmed |
| PR3 #574 `fix/role-management-authority` | Role update, delete and set-permissions require rank above the role and every permission it grants; `canManage`/`canEditDescription`; admin audit trail 404 for unknown users and 403 unless the caller reads their own trail or outranks the target; role events record the actor | Any `roles.manage` holder could change roles above their rank or with permissions they lack; any `users.view` holder could read any user's trail |
| PR4 #575 `feat/audit-job-actions` | Trigger, pause, resume, remove and restore are audited with the caller and `authorityScope: "platform"`, with frontend labels | Job actions left no trail |
| PR5 #576 `feat/role-permission-scope` | `RoleScope` on roles, `[PermissionScope]` on permission classes, `RoleAuthorityRules.IsPlatformOperatorRole`, `RolePermissionPolicy.Effective`, startup revocation of platform permissions on tenant roles, scope-aware role editor | Separates platform operation from tenant administration in data, API and UI |
| PR6 #577 `feat/admin-platform-section` | Admin navigation split into Administration and Platform from the route registry, with sections keyed by the backend `RoleScope` and a page-scope guard test; dead `*` branch removed from `hasPermission` | The UI mirrors the two scopes; `/users/me` never returns the wildcard |
| PR7 #578 `feat/request-log-enrichment` | Request logs carry `UserId` and `ActorScope`, recurring job logs `ActorScope` `system`; completion events use the configured logger, without the query string; database initialization logs through the configured logger, so the revocation Warning reaches OpenTelemetry | Who acted is visible in logs without PII |
| PR8 #579 `docs/multitenancy-seam` | `docs/multitenancy.md` (direction, upgrade note, roadmap), security seam section rewritten, stale docs and XML comments fixed; agent conventions (backend-api rule, security and backend convention skills) now state the authority rules | Readers and upgraders need the model and the steps in one place |
| PR9 (this PR) `feat/custom-role-rank` | Built-in ranks gapped to `User` 100, `Admin` 200, `Superuser` 300 and converged on startup; optional `rank` on role create and update (0 up to below the lowest platform rank and below the caller, fixed for built-in roles, raised above 0 only while every holder has a verified email, audited as `rank`/`previousRank`); startup stops on an out-of-range stored tenant rank; rank field, help text and badges in the role editor | Every account holds `User`, so a custom role fixed at 0 could never outrank a plain user, manage them or read their audit trail |

## Behaviour Changes

- On the first start after upgrading, Superuser converges to `Platform`, and platform permissions on tenant roles are revoked with one `SystemRevokePlatformPermissions` audit event and one Warning per role. Affected access tokens are rejected once (401) and refreshed.
- New error codes: `roles_rank_insufficient` (400), `roles_target_permissions_unheld` (403), `roles_platform_permission_not_assignable` (400), `roles_permissions_update_conflict` (400). The admin audit trail answers 404 and 403 where it used to answer 200.
- Role responses gain `scope`, `canManage` and `canEditDescription`; tokens, `/users/me` and role responses list only effective permissions.
- Job actions and role events appear in audit trails with the acting user.
- Role `rank` values change from 3/2/1 to 300/200/100 for `Superuser`, `Admin` and `User`; the first start converges them without rotating stamps. Role create and update accept an optional `rank` and can answer `roles_rank_out_of_range` and `roles_system_role_rank_cannot_be_changed` (400), and `roles_rank_insufficient` when the new rank is not below the caller's. Assigning a custom role ranked above 0 needs a verified email, and raising a role above 0 fails with `roles_rank_requires_verified_holders` (400) while a holder's email is unverified. Startup stops while a stored tenant role's rank is negative or 300 or more.
- Request-completion and database initialization logs follow the configured Serilog levels and reach OpenTelemetry. The invalid seed-user role Warning no longer prints the configured value.

The upgrade steps are in [Multitenancy](../multitenancy.md#upgrading-an-existing-project).

## Decisions & Reasoning

### Superuser becomes the platform operator

- **Choice**: The seeded Superuser is the only platform role; everything else is tenant scope
- **Alternatives considered**: Superuser as the tenant owner, with a new platform role above it
- **Reasoning**: Superuser is seeded from deployment config and already owned jobs and OAuth providers. Making it the tenant owner would have changed its meaning and its shipped error codes.

### Revoke platform grants on tenant roles at startup

- **Choice**: Delete them in one audited transaction and rotate the holders' security stamps
- **Alternatives considered**: Keep them stored but inert, since the effective-permission policy already ignores them
- **Reasoning**: Access tokens issued before the upgrade still carried them, and an inert grant is invisible in the role editor and silently dropped by the next save. Revoking makes the change immediate and leaves an audit record.

### No database check constraint on `Roles.Scope`

- **Choice**: A string column defaulting to `Tenant`; the seeder converges the built-in roles and aborts startup on a value it cannot interpret
- **Alternatives considered**: A check constraint with a hand-written backfill in each downstream migration
- **Reasoning**: A constraint breaks already-initialised databases on migration. Convergence at startup needs no manual SQL.

### Tenant scope lives in the DI scope

- **Choice**: A scoped `TenantContext`, set once through an internal `ITenantScopeSetter` that only the job dispatcher uses
- **Alternatives considered**: An `AsyncLocal` ambient scope
- **Reasoning**: The scope lives exactly as long as its DI scope and cannot leak into unrelated work. An architecture test keeps request code out of the system scope.

### Defer `TenantId` and the operator API

- **Choice**: No `TenantId` columns and no endpoint that creates or removes operators; operators come from seeding
- **Alternatives considered**: Nullable `TenantId` columns now; operator-only promotion endpoints
- **Reasoning**: Unused nullable columns commit the schema before the membership design exists and invite "null means global" filters. Seeding already covers creating and restoring an operator; an API for it would first need step-up authentication, two-person approval and full audit.

### Gapped ranks with rank stored on the role

- **Choice**: Built-in ranks 100/200/300 and a settable rank on custom roles, stored in the existing `auth.Roles.Rank` column, checked by one rule (`RoleRankRules`: at least 0, below the lowest platform definition rank) in the API and at startup, and read from the database on every request
- **Alternatives considered**: Keep 3/2/1 and add fractional or per-role offsets; rotate holders' security stamps on a rank change
- **Reasoning**: Gaps leave room for staff roles between the built-in ones without renumbering later. Rank is in no token or cache entry, so a change applies on the next request and rotating stamps would only force needless refreshes. The ceiling comes from the definitions, not stored rows, so a hand-edited platform row cannot pull it down.

### System-role permission sets: documented, not enforced

- **Choice**: Editing the `Admin` and `User` permission sets is classified as a platform action in the docs only
- **Alternatives considered**: Operator-only enforcement now
- **Reasoning**: An Admin editing the `User` role is a legitimate single-tenant workflow. Enforcement belongs with the change that turns system roles into templates shared by tenants.

## Verification

- PR1 to PR8 each ran the full backend suite (Unit, Architecture, Component, Api) and, where the frontend changed, vitest, lint and svelte-check, then three review rounds (backend, security, frontend, UX, plan, dead code as relevant).
- A real-Postgres upgrade from v1.3.0 passed:
  - Sessions of roles that lost a platform permission, and the operator's session, were rejected once (401); an unaffected user's session kept working.
  - Refresh tokens kept working, and the next access token carried the reduced permissions.
  - Superuser became `Platform`. Admin and a custom role lost `jobs.view`, with one `SystemRevokePlatformPermissions` event each.
  - A platform permission put back by hand in the database granted nothing, stayed hidden in the role editor and was removed by the next save.
  - A second boot changed nothing.
  - Job actions were audited with the operator as actor, and request logs carried `UserId` and `ActorScope` without PII.
- A fresh `init.sh` instance of the #578 head (PR8 changes only docs and comments) passed the frontend suite (424 tests) and the backend suites (Unit 143, Architecture 18, Component 941 with 14 skipped, Api 424). The Aspire stack booted healthy, and the seeded Superuser is `Platform`.
- The v1.3.0 upgrade was repeated on the #578 head: the first boot passed 32 of 32 checks, including the revocation Warnings in OpenTelemetry, and the second boot passed 6 of 6.
- PR9 passed the backend suites (Unit 144, Architecture 18, Component 987 with 14 skipped, Api 442) and the frontend suite (450 tests), lint and svelte-check. The `init.sh` instance, the Aspire boot, the upgrade runs and the browser pass in this section cover PR1 to PR8 and were not repeated for PR9.
- A browser pass as Superuser, Admin, a custom tenant role holding only `users.view` and a plain user, in English and Czech, at 375px and in the dark theme:
  - The Superuser sees Administration and Platform and the Platform badge.
  - Tenant role editors hide the platform permission groups.
  - A save request edited to add `jobs.view` to a tenant role is rejected with the translated message.
  - Job trigger, pause and resume work and appear in the audit trail.
  - Admin sees only Administration, the Platform pages redirect to the dashboard, and the Superuser role is read-only for Admin.
  - The `users.view` role sees only Users.

## Follow-Up Items

- [ ] The multitenancy roadmap in [Multitenancy](../multitenancy.md#roadmap)
- [ ] `IUserContext.IsInRole` has no callers and invites role-name checks; consider removing it
- [ ] The role cards say "1 users": `admin_roles_userCountLabel` has no plural forms
- [ ] A caller with `users.view` but not `roles.view` sees "Could not load available roles. Role assignment is temporarily unavailable." on a user's page, because the page always loads the role list, which needs `roles.view`
- [ ] Audit dates follow the browser locale, not the app language: `formatAuditDate` and `formatAuditDateFull` in `$lib/utils/audit.ts` pass no locale

The last three predate this stack; the browser pass found them.
