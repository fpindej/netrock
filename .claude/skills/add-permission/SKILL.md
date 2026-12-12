---
description: Add a permission constant across backend and frontend
user-invocable: true
---

Adds a permission constant across backend and frontend.

## Steps

**Backend:**

1. Add `public const string` field to the appropriate nested class in `src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs`. A new nested class declares the scope of its permissions with `[PermissionScope]`:
   ```csharp
   [PermissionScope(RoleScope.Tenant)]
   public static class Orders
   {
       public const string View = "orders.view";
       public const string Manage = "orders.manage";
   }
   ```
   `AppPermissions.All` discovers permissions via reflection - no manual registration needed. There is no default scope: discovery throws when a nested class lacks the attribute. Use `RoleScope.Tenant` unless the permission controls the platform itself (like `Jobs` or `OAuthProviders`): a `RoleScope.Platform` permission is only effective on platform-scope roles. Pin the new class's scope in `AppPermissionsTests.PermissionClass_ShouldDeclareExpectedScope` (`src/backend/tests/MyProject.Unit.Tests/Application/AppPermissionsTests.cs`).
2. Add `[RequirePermission(AppPermissions.Orders.View)]` to the relevant controller actions
3. *(Optional)* Add the permission to a role's `DefaultPermissions` in `AppRoles.Definitions` (`src/backend/MyProject.Application/Identity/Constants/AppRoles.cs`) - the startup seeder adds missing defaults without removing runtime grants. A platform-scope permission may only be a default of a platform-scope role: listing it on a tenant-scope role fails startup validation, and the seeder revokes any platform-scope permission stored on a tenant-scope role
4. Verify: `dotnet build src/backend/MyProject.slnx`

**Frontend:**

5. Add matching constants to `src/frontend/src/lib/utils/permissions.ts`:
   ```typescript
   Orders: {
       View: 'orders.view',
       Manage: 'orders.manage',
   },
   ```
6. Use in components: `hasPermission(user, Permissions.Orders.View)`
7. If adding a new admin page: register it in `adminRoutes` in `$lib/config/routes.ts` (path + permission + scope: the same `RoleScope` as the permission class's `[PermissionScope]` from step 1, so `'Tenant'` lists it under Administration and `'Platform'` under Platform; `routes.test.ts` fails on a mismatch), add its label and icon to `adminPageNav` in `$lib/components/layout/admin-nav.ts`, then guard in `+page.server.ts`:
   ```typescript
   if (!hasPermission(user, adminRoutes.orders.permission)) throw redirect(303, routes.dashboard);
   ```
8. Do not add admin pages to `AppSidebar.svelte` or `CommandPalette.svelte` by hand: both list them from the registry through `getAdminSections`, which still filters each page per permission and only groups the visible pages by scope
9. Verify: `cd src/frontend && pnpm run test && pnpm run format && pnpm run lint && pnpm run check`
