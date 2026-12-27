import { describe, expect, it } from 'vitest';
import type { User } from '#lib/types';
import { hasAnyPermission, hasPermission, Permissions } from './permissions';

/** Creates a minimal User object for testing. */
function makeUser(overrides: Partial<User> = {}): User {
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
		permissions: [],
		...overrides
	};
}

// ── hasPermission ───────────────────────────────────────────────────

describe('hasPermission', () => {
	it('returns true when user has the exact permission', () => {
		const user = makeUser({ permissions: [Permissions.Users.View] });
		expect(hasPermission(user, Permissions.Users.View)).toBe(true);
	});

	it('returns false when user lacks the permission', () => {
		const user = makeUser({ permissions: [Permissions.Users.View] });
		expect(hasPermission(user, Permissions.Users.Manage)).toBe(false);
	});

	it('returns false when user has no permissions', () => {
		const user = makeUser({ permissions: [] });
		expect(hasPermission(user, Permissions.Users.View)).toBe(false);
	});

	it('a literal * permission grants nothing', () => {
		// /users/me expands the platform operator role to the full permission list, so * never
		// reaches the client
		const user = makeUser({ permissions: ['*'] });
		expect(hasPermission(user, Permissions.Users.Manage)).toBe(false);
		expect(hasPermission(user, Permissions.Roles.Manage)).toBe(false);
		expect(hasPermission(user, Permissions.Jobs.Manage)).toBe(false);
		expect(hasPermission(user, Permissions.OAuthProviders.Manage)).toBe(false);
		expect(hasPermission(user, 'some.custom.permission')).toBe(false);
	});

	it('role names alone grant nothing without permissions', () => {
		const user = makeUser({ roles: ['Superuser'], permissions: [] });
		expect(hasPermission(user, Permissions.Users.Manage)).toBe(false);
	});

	it('returns false for null user', () => {
		expect(hasPermission(null, Permissions.Users.View)).toBe(false);
	});

	it('returns false for undefined user', () => {
		expect(hasPermission(undefined, Permissions.Users.View)).toBe(false);
	});

	it('returns false when permissions property is undefined', () => {
		const user = makeUser();
		Reflect.deleteProperty(user, 'permissions');
		expect(hasPermission(user, Permissions.Users.View)).toBe(false);
	});

	it('non-Superuser with explicit permission returns true', () => {
		const user = makeUser({
			roles: ['Admin'],
			permissions: [Permissions.Users.View, Permissions.Users.Manage]
		});
		expect(hasPermission(user, Permissions.Users.Manage)).toBe(true);
	});

	it('does not grant permissions from a different permission string', () => {
		const user = makeUser({ permissions: ['platform.users.view'] });
		expect(hasPermission(user, 'platform.users.view_pii')).toBe(false);
	});
});

// ── hasAnyPermission ────────────────────────────────────────────────

describe('hasAnyPermission', () => {
	it('returns true when user has one of the requested permissions', () => {
		const user = makeUser({ permissions: [Permissions.Users.View] });
		expect(hasAnyPermission(user, [Permissions.Users.View, Permissions.Users.Manage])).toBe(true);
	});

	it('returns true when user has all of the requested permissions', () => {
		const user = makeUser({
			permissions: [Permissions.Users.View, Permissions.Users.Manage]
		});
		expect(hasAnyPermission(user, [Permissions.Users.View, Permissions.Users.Manage])).toBe(true);
	});

	it('returns false when user has none of the requested permissions', () => {
		const user = makeUser({ permissions: [Permissions.Jobs.View] });
		expect(hasAnyPermission(user, [Permissions.Users.View, Permissions.Users.Manage])).toBe(false);
	});

	it('returns false for empty permissions list', () => {
		const user = makeUser({ permissions: [Permissions.Users.View] });
		expect(hasAnyPermission(user, [])).toBe(false);
	});

	it('a literal * permission satisfies no permission check', () => {
		const user = makeUser({ permissions: ['*'] });
		expect(hasAnyPermission(user, [Permissions.Users.Manage, Permissions.Roles.Manage])).toBe(
			false
		);
	});

	it('returns false for null user', () => {
		expect(hasAnyPermission(null, [Permissions.Users.View])).toBe(false);
	});

	it('returns false for undefined user', () => {
		expect(hasAnyPermission(undefined, [Permissions.Users.View])).toBe(false);
	});

	it('returns false for null user even with empty permissions list', () => {
		expect(hasAnyPermission(null, [])).toBe(false);
	});
});

// ── Permissions constant ────────────────────────────────────────────

describe('Permissions constant', () => {
	it('exposes Users permissions', () => {
		expect(Permissions.Users.View).toBe('platform.users.view');
		expect(Permissions.Users.ViewPii).toBe('platform.users.view_pii');
		expect(Permissions.Users.Manage).toBe('platform.users.manage');
		expect(Permissions.Users.AssignRoles).toBe('platform.users.assign_roles');
	});

	it('exposes Roles permissions', () => {
		expect(Permissions.Roles.View).toBe('platform.roles.view');
		expect(Permissions.Roles.Manage).toBe('platform.roles.manage');
	});

	it('exposes Jobs permissions', () => {
		expect(Permissions.Jobs.View).toBe('jobs.view');
		expect(Permissions.Jobs.Manage).toBe('jobs.manage');
	});

	it('exposes OAuthProviders permissions', () => {
		expect(Permissions.OAuthProviders.View).toBe('oauth_providers.view');
		expect(Permissions.OAuthProviders.Manage).toBe('oauth_providers.manage');
	});
});
