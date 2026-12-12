import { describe, expect, it } from 'vitest';
import type { User } from '$lib/types';
import { Permissions } from '$lib/utils/permissions';
import { adminRoutes, getAdminSections, type AdminSection } from './routes';

/** Creates a minimal User object holding the given permissions. */
function makeUser(permissions: string[]): User {
	return {
		id: '00000000-0000-0000-0000-000000000001',
		username: 'test@example.com',
		email: 'test@example.com',
		roles: [],
		permissions
	};
}

/** Every permission the frontend knows, as `/users/me` lists them for a grants-all role. */
const ALL_PERMISSIONS = Object.values(Permissions).flatMap((group) => Object.values(group));

/** The default permissions of the built-in Admin role (`AppRoles.Definitions`). */
const ADMIN_DEFAULT_PERMISSIONS = [
	Permissions.Users.View,
	Permissions.Users.Manage,
	Permissions.Users.AssignRoles,
	Permissions.Roles.View
];

describe('adminRoutes scopes', () => {
	it('lists users and roles under Administration and jobs and OAuth providers under Platform', () => {
		expect(adminRoutes.users.scope).toBe('tenant');
		expect(adminRoutes.roles.scope).toBe('tenant');
		expect(adminRoutes.jobs.scope).toBe('platform');
		expect(adminRoutes.oauthProviders.scope).toBe('platform');
	});
});

describe('getAdminSections', () => {
	it('shows a user with every permission both sections, Administration first', () => {
		const expected: AdminSection[] = [
			{ scope: 'tenant', pages: ['users', 'roles'] },
			{ scope: 'platform', pages: ['jobs', 'oauthProviders'] }
		];
		expect(getAdminSections(makeUser(ALL_PERMISSIONS))).toEqual(expected);
	});

	it('lists every registry page exactly once, in the section its scope names', () => {
		const sections = getAdminSections(makeUser(ALL_PERMISSIONS));

		const listed = sections.flatMap((section) => section.pages);
		expect(listed).toHaveLength(Object.keys(adminRoutes).length);
		expect(new Set(listed).size).toBe(listed.length);
		for (const section of sections) {
			for (const page of section.pages) {
				expect(adminRoutes[page].scope).toBe(section.scope);
			}
		}
	});

	it('shows the Admin role defaults only the Administration section', () => {
		const expected: AdminSection[] = [{ scope: 'tenant', pages: ['users', 'roles'] }];
		expect(getAdminSections(makeUser(ADMIN_DEFAULT_PERMISSIONS))).toEqual(expected);
	});

	it('shows a user with only platform permissions only the Platform section', () => {
		const expected: AdminSection[] = [{ scope: 'platform', pages: ['jobs', 'oauthProviders'] }];
		const user = makeUser([Permissions.Jobs.View, Permissions.OAuthProviders.View]);
		expect(getAdminSections(user)).toEqual(expected);
	});

	it('lists only the pages the user may open within a section', () => {
		const expected: AdminSection[] = [
			{ scope: 'tenant', pages: ['roles'] },
			{ scope: 'platform', pages: ['oauthProviders'] }
		];
		const user = makeUser([Permissions.Roles.View, Permissions.OAuthProviders.View]);
		expect(getAdminSections(user)).toEqual(expected);
	});

	it('keeps the section order when only later pages are visible', () => {
		const user = makeUser([Permissions.Jobs.View, Permissions.Roles.View]);
		expect(getAdminSections(user).map((section) => section.scope)).toEqual(['tenant', 'platform']);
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

	it('returns no section for a literal * permission', () => {
		expect(getAdminSections(makeUser(['*']))).toEqual([]);
	});

	it('returns no section without a user', () => {
		expect(getAdminSections(null)).toEqual([]);
		expect(getAdminSections(undefined)).toEqual([]);
	});
});
