import type { Path } from '$app/types';
import type { User } from '#lib/types';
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

/** Presentation groups within platform administration. Both require platform permissions. */
const adminGroups = ['Accounts', 'Platform'] as const;
export type AdminGroup = (typeof adminGroups)[number];

interface AdminRoute {
	path: Path;
	permission: PermissionValue;
	group: AdminGroup;
}

/** Every admin page. Registry order is the order pages are listed in within their section. */
export const adminRoutes = {
	users: { path: 'admin/users', permission: Permissions.Users.View, group: 'Accounts' },
	roles: { path: 'admin/roles', permission: Permissions.Roles.View, group: 'Accounts' },
	jobs: { path: 'admin/jobs', permission: Permissions.Jobs.View, group: 'Platform' },
	audit: { path: 'admin/audit', permission: Permissions.Audit.View, group: 'Platform' },
	oauthProviders: {
		path: 'admin/oauth-providers',
		permission: Permissions.OAuthProviders.View,
		group: 'Platform'
	},
	workspaces: {
		path: 'admin/workspaces',
		permission: Permissions.Workspaces.Manage,
		group: 'Platform'
	},
	assistant: {
		path: 'admin/assistant',
		permission: Permissions.AssistantSettings.Manage,
		group: 'Platform'
	}
} as const satisfies Record<string, AdminRoute>;

/** Key of an admin page in {@link adminRoutes}. */
export type AdminRouteKey = keyof typeof adminRoutes;

/** An admin section with the pages in it that the user may open, in registry order. Never empty. */
export interface AdminSection {
	group: AdminGroup;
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
	return adminGroups
		.map((group) => ({ group, pages: visible.filter((key) => adminRoutes[key].group === group) }))
		.filter((section) => section.pages.length > 0);
}
