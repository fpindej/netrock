import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import type { User } from '#lib/types';
import { Permissions } from '#lib/utils/permissions.ts';
import { adminRoutes, getAdminSections, type AdminSection } from './routes';

/** Creates a minimal User object holding the given permissions. */
function makeUser(permissions: string[]): User {
	return {
		id: '00000000-0000-0000-0000-000000000001',
		username: 'test@example.com',
		email: 'test@example.com',
		hasAvatar: false,
		roles: [],
		emailConfirmed: true,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true,
		permissions
	};
}

/**
 * Every permission the frontend knows, as `/users/me` lists them for the platform operator role
 * (Superuser).
 */
const ALL_PERMISSIONS = Object.values(Permissions).flatMap((group) => Object.values(group));

/** Example explicitly delegated platform account administrator. */
const ACCOUNT_ADMIN_PERMISSIONS = [
	Permissions.Users.View,
	Permissions.Users.Manage,
	Permissions.Users.AssignRoles,
	Permissions.Roles.View
];

/**
 * Maps each permission value in the backend `AppPermissions.cs` to the scope its nested class
 * declares with `[PermissionScope(RoleScope.X)]`. A class body holds only constants and doc
 * comments, so it ends at its first closing brace, and the outer class's own constants
 * (`ClaimType`, `Wildcard`) are never read.
 */
function parsePermissionScopes(source: string): Map<string, string> {
	const scopes = new Map<string, string>();
	const classes = source.matchAll(
		/\[PermissionScope\(RoleScope\.(\w+)\)\]\s*public static class \w+\s*\{([^}]*)\}/g
	);
	// Every group takes part in a match: the defaults only satisfy noUncheckedIndexedAccess
	for (const [, scope = '', body = ''] of classes) {
		for (const [, value = ''] of body.matchAll(/public const string \w+ = "([^"]+)";/g)) {
			scopes.set(value, scope);
		}
	}
	return scopes;
}

/**
 * The scope the backend declares for each permission value, so that an admin page is listed under
 * the scope of the permission that guards it. The `frontend` paths filter in
 * `.github/workflows/ci.yml` also matches `AppPermissions.cs`, so a backend-only change to it runs
 * these tests. Renaming the project must rename this path and that filter along with the directory.
 */
const BACKEND_PERMISSION_SCOPES = parsePermissionScopes(
	readFileSync(
		new URL(
			'../../../../backend/MyProject.Application/Identity/Constants/AppPermissions.cs',
			import.meta.url
		),
		'utf8'
	)
);

describe('adminRoutes scopes', () => {
	it('lists users and roles under Administration and jobs and OAuth providers under Platform', () => {
		expect(adminRoutes.users.group).toBe('Accounts');
		expect(adminRoutes.roles.group).toBe('Accounts');
		expect(adminRoutes.jobs.group).toBe('Platform');
		expect(adminRoutes.oauthProviders.group).toBe('Platform');
	});

	it('finds the backend scope of every permission the frontend knows', () => {
		// Guards the parser: a class or constant it misses would leave a page below without a scope
		expect(
			ALL_PERMISSIONS.filter((permission) => !BACKEND_PERMISSION_SCOPES.has(permission))
		).toEqual([]);
		expect(BACKEND_PERMISSION_SCOPES.get(Permissions.Users.View)).toBe('Platform');
		expect(BACKEND_PERMISSION_SCOPES.get(Permissions.Jobs.View)).toBe('Platform');
		expect(BACKEND_PERMISSION_SCOPES.has('*')).toBe(false);
	});

	it.each(Object.entries(adminRoutes))(
		'restricts the %s page to a backend platform permission',
		(_page, route) => {
			const backendScope = BACKEND_PERMISSION_SCOPES.get(route.permission);
			expect(
				backendScope,
				`no [PermissionScope] class in AppPermissions.cs declares "${route.permission}"`
			).toBeDefined();
			expect(backendScope).toBe('Platform');
		}
	);
});

describe('getAdminSections', () => {
	it('shows a user with every permission both sections in the study order, Administration first', () => {
		const expected: AdminSection[] = [
			{ group: 'Accounts', pages: ['users', 'roles'] },
			{ group: 'Platform', pages: ['jobs', 'audit', 'oauthProviders', 'workspaces', 'assistant'] }
		];
		expect(getAdminSections(makeUser(ALL_PERMISSIONS))).toEqual(expected);
	});

	it('lists the audit log under Platform only for audit.view, never for platform.users.view', () => {
		expect(
			getAdminSections(
				makeUser(['platform.users.view', 'platform.users.view_pii', 'platform.roles.view'])
			)
		).toEqual([{ group: 'Accounts', pages: ['users', 'roles'] }]);
		expect(getAdminSections(makeUser(['audit.view']))).toEqual([
			{ group: 'Platform', pages: ['audit'] }
		]);
	});

	it('lists every registry page exactly once, in the section its scope names', () => {
		const sections = getAdminSections(makeUser(ALL_PERMISSIONS));

		const listed = sections.flatMap((section) => section.pages);
		expect(listed).toHaveLength(Object.keys(adminRoutes).length);
		expect(new Set(listed).size).toBe(listed.length);
		for (const section of sections) {
			for (const page of section.pages) {
				expect(adminRoutes[page].group).toBe(section.group);
			}
		}
	});

	it('shows account administrators only the Administration section', () => {
		const expected: AdminSection[] = [{ group: 'Accounts', pages: ['users', 'roles'] }];
		expect(getAdminSections(makeUser(ACCOUNT_ADMIN_PERMISSIONS))).toEqual(expected);
	});

	it('shows a user with only platform permissions only the Platform section', () => {
		const expected: AdminSection[] = [{ group: 'Platform', pages: ['jobs', 'oauthProviders'] }];
		const user = makeUser([Permissions.Jobs.View, Permissions.OAuthProviders.View]);
		expect(getAdminSections(user)).toEqual(expected);
	});

	it('lists only the pages the user may open within a section', () => {
		const expected: AdminSection[] = [
			{ group: 'Accounts', pages: ['roles'] },
			{ group: 'Platform', pages: ['oauthProviders'] }
		];
		const user = makeUser([Permissions.Roles.View, Permissions.OAuthProviders.View]);
		expect(getAdminSections(user)).toEqual(expected);
	});

	it('keeps the section order when only later pages are visible', () => {
		const user = makeUser([Permissions.Jobs.View, Permissions.Roles.View]);
		expect(getAdminSections(user).map((section) => section.group)).toEqual([
			'Accounts',
			'Platform'
		]);
	});

	it('gates each page on its view permission, not on manage permissions', () => {
		const user = makeUser([
			Permissions.Users.Manage,
			Permissions.Roles.Manage,
			Permissions.Jobs.Manage,
			Permissions.OAuthProviders.Manage
		]);
		expect(getAdminSections(user)).toEqual([]);
	});

	it('returns no section for a user without admin permissions', () => {
		expect(getAdminSections(makeUser([]))).toEqual([]);
	});

	it('hides account administration from legacy administrators', () => {
		expect(getAdminSections(makeUser(['users.view', 'roles.view', 'users.manage']))).toEqual([]);
	});

	it('returns no section for a literal * permission', () => {
		expect(getAdminSections(makeUser(['*']))).toEqual([]);
	});

	it('returns no section without a user', () => {
		expect(getAdminSections(null)).toEqual([]);
		expect(getAdminSections(undefined)).toEqual([]);
	});
});
