import type { Path } from '$app/types';
import type { RoleScope, User } from '#lib/types';
import { hasPermission, Permissions } from '#lib/utils/permissions.ts';

/**
 * Centralized route path constants.
 * Use these instead of hardcoding path strings to keep navigation targets
 * in sync and make route changes a single-point edit.
 *
 * Values are SvelteKit `Path`s (no leading slash), type-checked against the real routes. In
 * components pass them to `resolve()` from `$app/paths`; server `redirect()` locations prefix
 * the slash themselves (`/${routes.dashboard}`), since `resolve()` returns relative paths while
 * a request is being rendered.
 */
export const routes = {
	dashboard: 'dashboard',
	assistant: 'assistant',
	login: 'login',
	register: 'register',
	forgotPassword: 'forgot-password',
	profile: 'profile',
	settings: 'settings'
} as const satisfies Record<string, Path>;

/**
 * Union of all permission string literals from the Permissions object.
 * Catches typos at compile time - only known permission values are accepted.
 */
type PermissionValue = {
	[
		Group in keyof typeof Permissions
	]: (typeof Permissions)[Group][keyof (typeof Permissions)[Group]];
}[keyof typeof Permissions];

/**
 * Admin sections in display order, by role scope. `Tenant` (Administration) administers the
 * application's own users and roles; `Platform` operates the deployment itself (background jobs,
 * OAuth providers, the audit log across all users), which belongs to the platform operator rather
 * than to the application's administrators.
 */
const adminScopes: readonly RoleScope[] = ['Tenant', 'Platform'];

/**
 * Admin route registry entry - pairs a path with its required RBAC permission and the scope of the
 * admin section it is listed under, which is the scope the backend declares for that permission
 * (`routes.test.ts` checks it against `AppPermissions.cs`). Consumed by route guards, sidebar,
 * command palette, dashboard, and breadcrumbs so that path-permission pairs are never duplicated.
 */
interface AdminRoute {
	path: Path;
	permission: PermissionValue;
	scope: RoleScope;
}

/** Every admin page. Registry order is the order pages are listed in within their section. */
export const adminRoutes = {
	users: { path: 'admin/users', permission: Permissions.Users.View, scope: 'Tenant' },
	roles: { path: 'admin/roles', permission: Permissions.Roles.View, scope: 'Tenant' },
	jobs: { path: 'admin/jobs', permission: Permissions.Jobs.View, scope: 'Platform' },
	audit: { path: 'admin/audit', permission: Permissions.Audit.View, scope: 'Platform' },
	oauthProviders: {
		path: 'admin/oauth-providers',
		permission: Permissions.OAuthProviders.View,
		scope: 'Platform'
	},
	workspaces: {
		path: 'admin/workspaces',
		permission: Permissions.Workspaces.Manage,
		scope: 'Platform'
	},
	assistant: {
		path: 'admin/assistant',
		permission: Permissions.AssistantSettings.Manage,
		scope: 'Platform'
	}
} as const satisfies Record<string, AdminRoute>;

/** Key of an admin page in {@link adminRoutes}. */
export type AdminRouteKey = keyof typeof adminRoutes;

/** An admin section with the pages in it that the user may open, in registry order. Never empty. */
export interface AdminSection {
	scope: RoleScope;
	pages: AdminRouteKey[];
}

/** Narrows an `Object.keys` entry to a registry key, so no cast is needed. */
function isAdminRouteKey(key: string): key is AdminRouteKey {
	return Object.hasOwn(adminRoutes, key);
}

/** Every admin page key, in registry order. */
const adminRouteKeys: readonly AdminRouteKey[] = Object.keys(adminRoutes).filter(isAdminRouteKey);

/**
 * The admin pages the user may open, grouped into sections in display order. A section with no
 * page the user may open is left out, so callers render every section they get. Navigation only:
 * the admin layout and each page guard their own permission, and the API is authoritative.
 */
export function getAdminSections(user: User | null | undefined): AdminSection[] {
	const visible = adminRouteKeys.filter((key) => hasPermission(user, adminRoutes[key].permission));
	return adminScopes
		.map((scope) => ({ scope, pages: visible.filter((key) => adminRoutes[key].scope === scope) }))
		.filter((section) => section.pages.length > 0);
}

/**
 * The page a link to a whole admin section opens: the first page in it the user may open, or
 * `undefined` when they may open none, in which case the section is not linked at all.
 */
export function getAdminSectionLanding(
	user: User | null | undefined,
	scope: RoleScope
): AdminRouteKey | undefined {
	return getAdminSections(user).find((section) => section.scope === scope)?.pages[0];
}
