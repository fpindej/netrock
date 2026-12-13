---
description: Add or move a permission - a new constant in AppPermissions.cs, a permission-gated endpoint, a permission-gated admin page, or moving a permission between tenant and platform scope. Covers the backend constant, scope pin tests, default grants and the frontend mirror.
user-invocable: true
---

Copy the closest existing class: `AppPermissions.Roles` (Tenant) or `AppPermissions.Jobs` (Platform) in `src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs`, with its mirror in `src/frontend/src/lib/utils/permissions.ts`.

## Backend

- Permissions live in a nested class that carries `[PermissionScope(RoleScope.X)]`. There is no default scope: discovery throws at startup when the attribute is missing. `AppPermissions.All` is found by reflection, so there is no registry to update.
- Use `Tenant` unless the permission controls the platform itself (like `Jobs` or `OAuthProviders`). A `Platform` permission is effective only on platform-scope roles.
- Pin the scope in `src/backend/tests/MyProject.Unit.Tests/Application/AppPermissionsTests.cs`:
  - a new class gets an `InlineData` row in `PermissionClass_ShouldDeclareExpectedScope`;
  - every new platform permission is added to `Platform_ShouldContainExactlyThePlatformScopePermissions`.
- Gate actions with `[RequirePermission(AppPermissions.X.Y)]` on each action. Never use a class-level `[Authorize(Roles = ...)]`.
- Default grants are optional, through `DefaultPermissions` in `AppRoles.Definitions` (`AppRoles.cs`). The seeder adds missing defaults and never removes runtime grants.
- A platform permission listed as a default of a tenant role fails startup validation. The seeder also revokes platform permissions stored on tenant roles, so moving a permission to platform scope takes it away from every tenant role at the next startup.

## Frontend

- Add the constant to `permissions.ts`. `hasPermission` is exact-match: it relies on `/users/me` expanding the wildcard, so `*` is never exposed to the client.
- The role editor (`$lib/components/admin/RolePermissionEditor.svelte`) shows raw permission strings; there are no per-permission i18n labels yet. If the task asks for labels, add them for every permission in every locale and use them wherever permissions are shown, not just for the new one.
- For a gated admin page, follow /new-page (`.claude/skills/new-page/SKILL.md`). The coupling that belongs to this skill: the page's `adminRoutes` `scope` must equal the permission class's `[PermissionScope]`. `routes.test.ts` parses `AppPermissions.cs` and fails on a mismatch, so a scope change moves the page to the other section too. The page also needs `ContentHeader.svelte` breadcrumb entries, which are not type-checked.

## Couplings outside src/

- The `frontend` paths filter in `.github/workflows/ci.yml` matches `AppPermissions.cs`, so a backend-only permission change still runs `routes.test.ts`. Run the frontend checks too (see CLAUDE.md Verification). If the file ever moves, update the path there and in `docs/multitenancy.md` (Tests).
- A new or moved platform-scope class changes the platform lists in `docs/security.md`, `docs/multitenancy.md`, `docs/troubleshooting.md`, `docs/architecture.md`, `docs/features.md` and `docs/before-you-ship.md` (FILEMAP.md, `AppPermissions.cs` row).
