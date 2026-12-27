/**
 * Tests for the admin layout server guard - the permission boundary for admin routes.
 *
 * The admin layout requires at least one of: platform.users.view, platform.roles.view, jobs.view, or oauth_providers.view.
 * Users without any of these permissions are redirected to /dashboard.
 *
 * Follows the same pattern as the parent (app) layout test.
 */
import { describe, expect, it, vi } from 'vitest';
import { isRedirect } from '@sveltejs/kit';
import { load } from './+layout.server';

type LoadEvent = Parameters<typeof load>[0];

/**
 * The built-in Admin role as `/users/me` returns it: its default permissions
 * (`AppRoles.Definitions`). Admin is a tenant role, so it never holds a platform permission
 * (`jobs.*`, `oauth_providers.*`).
 */
const MOCK_ADMIN_USER = {
	id: '00000000-0000-0000-0000-000000000001',
	username: 'admin@example.com',
	email: 'admin@example.com',
	firstName: 'Admin',
	lastName: 'User',
	roles: ['Admin'],
	permissions: [
		'platform.users.view',
		'platform.users.manage',
		'platform.users.assign_roles',
		'platform.roles.view'
	],
	emailConfirmed: true
};

const MOCK_REGULAR_USER = {
	id: '00000000-0000-0000-0000-000000000002',
	username: 'user@example.com',
	email: 'user@example.com',
	firstName: 'Regular',
	lastName: 'User',
	roles: ['User'],
	permissions: [],
	emailConfirmed: true
};

/**
 * The platform operator role (Superuser) as `/users/me` returns it: the backend expands the role's
 * `*` to every permission in `AppPermissions.All`, platform permissions included, so the frontend
 * only ever sees explicit values.
 */
const MOCK_SUPERUSER_USER = {
	id: '00000000-0000-0000-0000-000000000003',
	username: 'superuser@example.com',
	email: 'superuser@example.com',
	firstName: 'Super',
	lastName: 'Admin',
	roles: ['Superuser'],
	permissions: [
		'platform.users.view',
		'platform.users.view_pii',
		'platform.users.manage',
		'platform.users.assign_roles',
		'platform.users.manage_2fa',
		'platform.roles.view',
		'platform.roles.manage',
		'oauth_providers.view',
		'oauth_providers.manage',
		'jobs.view',
		'jobs.manage'
	],
	emailConfirmed: true
};

/** Stubs for all `ServerLoadEvent` properties the load function does NOT use. */
const EVENT_DEFAULTS = {
	cookies: {
		get: vi.fn(),
		getAll: vi.fn(() => []),
		set: vi.fn(),
		delete: vi.fn(),
		serialize: vi.fn(),
		parse: vi.fn()
	},
	fetch: vi.fn() as typeof fetch,
	getClientAddress: () => '127.0.0.1',
	locals: { user: null, locale: 'en' },
	params: {},
	platform: undefined,
	request: new Request('http://localhost'),
	route: { id: '/(app)/admin' },
	setHeaders: vi.fn(),
	url: new URL('http://localhost/admin'),
	isDataRequest: false,
	isSubRequest: false,
	isRemoteRequest: false,
	tracing: { enabled: false, root: {}, current: {} },
	depends: vi.fn(),
	untrack: <T>(fn: () => T): T => fn()
};

/** Builds a complete mock SvelteKit load event for the admin layout. */
function mockLoadEvent(
	user: typeof MOCK_ADMIN_USER | typeof MOCK_REGULAR_USER | typeof MOCK_SUPERUSER_USER
) {
	return {
		...EVENT_DEFAULTS,
		parent: vi.fn().mockResolvedValue({ user })
	} as LoadEvent;
}

/** Asserts that a load function throws a SvelteKit redirect. */
async function expectRedirect(fn: () => ReturnType<typeof load>, status: number, location: string) {
	try {
		await fn();
		expect.fail('Expected redirect to be thrown');
	} catch (e) {
		expect(isRedirect(e)).toBe(true);
		if (isRedirect(e)) {
			expect(e.status).toBe(status);
			expect(e.location).toBe(location);
		}
	}
}

describe('admin layout server load', () => {
	// ── Allowed access ──────────────────────────────────────────────

	it('Admin with its tenant permissions only - returns user data', async () => {
		const result = await load(mockLoadEvent(MOCK_ADMIN_USER));
		expect(result).toEqual({ user: MOCK_ADMIN_USER });
	});

	it('Superuser with every permission, platform included - returns user data', async () => {
		const result = await load(mockLoadEvent(MOCK_SUPERUSER_USER));
		expect(result).toEqual({ user: MOCK_SUPERUSER_USER });
	});

	// The gate reads permissions, not roles: each registry permission opens it on its own
	it('user with only platform.users.view - returns user data', async () => {
		const user = { ...MOCK_REGULAR_USER, permissions: ['platform.users.view'] };
		const result = await load(mockLoadEvent(user));
		expect(result).toEqual({ user });
	});

	it('user with only platform.roles.view - returns user data', async () => {
		const user = { ...MOCK_REGULAR_USER, permissions: ['platform.roles.view'] };
		const result = await load(mockLoadEvent(user));
		expect(result).toEqual({ user });
	});

	it('user with only jobs.view - returns user data', async () => {
		const user = { ...MOCK_REGULAR_USER, permissions: ['jobs.view'] };
		const result = await load(mockLoadEvent(user));
		expect(result).toEqual({ user });
	});

	it('user with only oauth_providers.view - returns user data', async () => {
		const user = { ...MOCK_REGULAR_USER, permissions: ['oauth_providers.view'] };
		const result = await load(mockLoadEvent(user));
		expect(result).toEqual({ user });
	});

	// ── Denied access ───────────────────────────────────────────────

	it('user without admin permissions - redirects to /dashboard', async () => {
		await expectRedirect(() => load(mockLoadEvent(MOCK_REGULAR_USER)), 303, '/dashboard');
	});

	it('user with unrelated permissions - redirects to /dashboard', async () => {
		const user = { ...MOCK_REGULAR_USER, permissions: ['some.other.permission'] };
		await expectRedirect(() => load(mockLoadEvent(user)), 303, '/dashboard');
	});

	it('user with only a literal * permission - redirects to /dashboard', async () => {
		const user = { ...MOCK_REGULAR_USER, permissions: ['*'] };
		await expectRedirect(() => load(mockLoadEvent(user)), 303, '/dashboard');
	});
});
