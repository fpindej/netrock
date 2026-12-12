# Multitenancy Preparation

**Date**: 2026-12-12
**Scope**: An 8-PR stack that prepares NETrock for multitenancy while it stays single-tenant: role authority behind one resolver, a platform-operator lockout guard, role and audit-trail authority fixes, audited platform job actions, role and permission scope, a split admin navigation, actor tags on logs, and the documentation.

## Summary

The seeded Superuser is now the platform operator, the only `Platform` role, and `Admin`, `User` and custom roles are `Tenant` roles. Every authority decision goes through one resolver, one evaluator and a few guards, so a tenancy layer can scope authority without touching their callers. Along the way the stack closed existing gaps: role CRUD authority, the admin audit-trail read, platform permissions on tenant roles and unaudited job actions.

## Changes Made

| PR | Change | Reason |
|----|--------|--------|
| PR1 #572 `refactor/role-authority-resolver` | `IRoleAuthorityResolver` resolves roles, rank and permissions by role id in a `TenantScope`; `ITenantContext` (requests `SingleTenant`, recurring jobs `System`) | One authority seam, matched by id so per-tenant role names cannot collide |
| PR2 #573 `refactor/platform-operator-guard` | `IPlatformOperatorGuard` checks the last-operator invariant before and after the change in one serializable transaction; renamed constants keep their wire codes; seeding promotes an existing account only when its email is confirmed | One lockout rule for three call sites; shipped codes are a contract; anyone can register the seed email unconfirmed |
| PR3 #574 `fix/role-management-authority` | Role update, delete and set-permissions require rank above the role and every permission it grants; `canManage`/`canEditDescription`; admin audit trail 404 for unknown users and 403 unless the caller reads their own trail or outranks the target; role events record the actor | Any `roles.manage` holder could change roles above their rank or with permissions they lack; any `users.view` holder could read any user's trail |
| PR4 #575 `feat/audit-job-actions` | Trigger, pause, resume, remove and restore are audited with the caller and `authorityScope: "platform"`, with frontend labels | Job actions left no trail |
| PR5 #576 `feat/role-permission-scope` | `RoleScope` on roles, `[PermissionScope]` on permission classes, `RoleAuthorityRules.IsPlatformOperatorRole`, `RolePermissionPolicy.Effective`, startup revocation of platform permissions on tenant roles, scope-aware role editor | Separates platform operation from tenant administration in data, API and UI |
| PR6 #577 `feat/admin-platform-section` | Admin navigation split into Administration and Platform from the route registry; dead `*` branch removed from `hasPermission` | The UI mirrors the two scopes; `/users/me` never returns the wildcard |
| PR7 #578 `feat/request-log-enrichment` | Request logs carry `UserId` and `ActorScope`, recurring job logs `ActorScope` `system`; completion events use the configured logger, without the query string | Who acted is visible in logs without PII |
| PR8 (this PR) `docs/multitenancy-seam` | `docs/multitenancy.md` (direction, upgrade note, roadmap), security seam section rewritten, stale docs and XML comments fixed; agent conventions (backend-api rule, security and backend convention skills) now state the authority rules | Readers and upgraders need the model and the steps in one place |

## Behaviour Changes

- On the first start after upgrading, Superuser converges to `Platform`, and platform permissions on tenant roles are revoked with one `SystemRevokePlatformPermissions` audit event and one Warning per role. Affected access tokens are rejected once (401) and refreshed.
- New error codes: `roles_rank_insufficient` (400), `roles_target_permissions_unheld` (403), `roles_platform_permission_not_assignable` (400), `roles_permissions_update_conflict` (400). The admin audit trail answers 404 and 403 where it used to answer 200.
- Role responses gain `scope`, `canManage` and `canEditDescription`; tokens, `/users/me` and role responses list only effective permissions.
- Job actions and role events appear in audit trails with the acting user.
- Request-completion logs follow the configured Serilog levels and reach OpenTelemetry.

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

### System-role permission sets: documented, not enforced

- **Choice**: Editing the `Admin` and `User` permission sets is classified as a platform action in the docs only
- **Alternatives considered**: Operator-only enforcement now
- **Reasoning**: An Admin editing the `User` role is a legitimate single-tenant workflow. Enforcement belongs with the change that turns system roles into templates shared by tenants.

## Verification

- Every PR ran the full backend suite (Unit, Architecture, Component, Api) and, where the frontend changed, vitest, lint and svelte-check, then three review rounds (backend, security, frontend, UX, plan, dead code as relevant).
- A real-Postgres upgrade from v1.3.0 passed:
  - Sessions of roles that lost a platform permission, and the operator's session, were rejected once (401); an unaffected user's session kept working.
  - Refresh tokens kept working, and the next access token carried the reduced permissions.
  - Superuser became `Platform`. Admin and a custom role lost `jobs.view`, with one `SystemRevokePlatformPermissions` event each.
  - A platform permission put back by hand in the database granted nothing, stayed hidden in the role editor and was removed by the next save.
  - A second boot changed nothing.
  - Job actions were audited with the operator as actor, and request logs carried `UserId` and `ActorScope` without PII.

## Follow-Up Items

- [ ] Fresh-instance check: the seeded Superuser is `Platform`, and sign-in, the role editor, the audit trail and the jobs page work
- [ ] Browser pass over the admin area as Admin and as Superuser
- [ ] The multitenancy roadmap in [Multitenancy](../multitenancy.md#roadmap)
- [ ] In flight on #577: the admin navigation scope switches to the `RoleScope` type
- [ ] In flight on #578: startup seeding logs move to the configured Serilog logger, so the revocation Warning also reaches OpenTelemetry
- [ ] `IUserContext.IsInRole` has no callers and invites role-name checks; consider removing it
