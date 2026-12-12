import type { User } from '$lib/types';
import { hasPermission, Permissions } from '$lib/utils/permissions';

/**
 * Centralized route path constants.
 * Use these instead of hardcoding path strings to keep navigation targets
 * in sync and make route changes a single-point edit.
 */
export const routes = {
	dashboard: '/dashboard',
	login: '/login',
	register: '/register',
	forgotPassword: '/forgot-password',
	profile: '/profile',
	settings: '/settings'
} as const;

/**
 * Union of all permission string literals from the Permissions object.
 * Catches typos at compile time - only known permission values are accepted.
 */
type PermissionValue =
	(typeof Permissions)[keyof typeof Permissions][keyof (typeof Permissions)[keyof typeof Permissions]];

/**
 * Admin sections in display order. `tenant` administers the application's own users and roles;
 * `platform` operates the deployment itself (background jobs, OAuth providers), which belongs to
 * the platform operator rather than to the application's administrators.
 */
const adminScopes = ['tenant', 'platform'] as const;

/** The admin section a page is listed under. */
export type AdminScope = (typeof adminScopes)[number];

/**
 * Admin route registry entry - pairs a path with its required RBAC permission and the admin
 * section it is listed under. Consumed by route guards, sidebar, command palette, dashboard, and
 * breadcrumbs so that path-permission pairs are never duplicated.
 */
interface AdminRoute {
	path: string;
	permission: PermissionValue;
	scope: AdminScope;
}

/** Every admin page. Registry order is the order pages are listed in within their section. */
export const adminRoutes = {
	users: { path: '/admin/users', permission: Permissions.Users.View, scope: 'tenant' },
	roles: { path: '/admin/roles', permission: Permissions.Roles.View, scope: 'tenant' },
	jobs: { path: '/admin/jobs', permission: Permissions.Jobs.View, scope: 'platform' },
	oauthProviders: {
		path: '/admin/oauth-providers',
		permission: Permissions.OAuthProviders.View,
		scope: 'platform'
	}
} as const satisfies Record<string, AdminRoute>;

/** Key of an admin page in {@link adminRoutes}. */
export type AdminRouteKey = keyof typeof adminRoutes;

/** An admin section with the pages in it that the user may open, in registry order. Never empty. */
export interface AdminSection {
	scope: AdminScope;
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
