import { beforeEach, describe, expect, it, vi } from 'vitest';
import { isHttpError, isRedirect } from '@sveltejs/kit';
import { MOCK_USER, createMockLoadEvent } from '../../../../../test-utils';

/** Mock API client - every GET is answered by `mockGet`, keyed on the path. */
const mockGet = vi.fn();
vi.mock('#lib/api', async (importOriginal) => {
	const actual = await importOriginal<typeof import('#lib/api')>();
	return {
		...actual,
		createApiClient: () => ({ GET: (...args: unknown[]) => mockGet(...args) })
	};
});

// Import AFTER mocks are set up
const { load } = await import('./+page.server');

type LoadEvent = Parameters<typeof load>[0];

// Ranks that are no built-in role's, so a change to the built-in ranks never touches this file.
const ROLE = { id: 'support', name: 'Support', rank: 2551, scope: 'Platform' };
const PERMISSION_GROUPS = [
	{ category: 'Users', scope: 'Platform', permissions: ['platform.users.view'] }
];
const ROLES = [ROLE, { id: 'helper', name: 'Helper', rank: 1733, scope: 'Platform' }];
const AUTHORITY = {
	rank: 3109,
	highestRoles: [],
	canManageRoles: true,
	tenantRankCeiling: 4217
};

/** Builds a load event for the role detail page with the given caller permissions. */
function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/roles/[id]' },
		params: { id: 'support' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/admin/roles/support')
	}) as unknown as LoadEvent;
}

/**
 * Answers each GET with its data, or with the given failure status for the listed paths; the
 * `empty` paths answer 200 without a body.
 */
function mockApi(failures: Record<string, number> = {}, empty: string[] = []) {
	const data: Record<string, unknown> = {
		'/api/v1/admin/roles/{id}': ROLE,
		'/api/v1/admin/permissions': PERMISSION_GROUPS,
		'/api/v1/admin/roles': ROLES,
		'/api/v1/admin/roles/authority': AUTHORITY
	};
	mockGet.mockImplementation((path: string) => {
		const status = failures[path] ?? 200;
		const ok = status >= 200 && status < 300;
		return Promise.resolve({
			response: { ok, status },
			data: ok && !empty.includes(path) ? data[path] : undefined,
			error: ok ? undefined : { title: 'Failed' }
		});
	});
}

describe('admin role detail page server load', () => {
	beforeEach(() => {
		vi.spyOn(console, 'warn').mockImplementation(() => {});
	});

	it('redirects a caller without platform.roles.view to the dashboard', async () => {
		mockApi();
		try {
			await load(mockLoadEvent([]));
			expect.fail('Expected redirect to be thrown');
		} catch (e) {
			expect(isRedirect(e)).toBe(true);
			if (isRedirect(e)) expect(e.location).toBe('/dashboard');
		}
	});

	it('loads the role, permissions, roles list and caller authority', async () => {
		mockApi();
		const result = await load(mockLoadEvent(['platform.roles.view']));

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/roles/authority');
		expect(result).toEqual({
			role: ROLE,
			roles: ROLES,
			rolesLoadFailed: false,
			authority: AUTHORITY,
			permissionGroups: PERMISSION_GROUPS,
			permissionsLoadFailed: false
		});
	});

	it('returns a 404 for a historical role even if the API returns its details', async () => {
		mockApi();
		mockGet.mockResolvedValueOnce({
			response: { ok: true, status: 200 },
			data: { ...ROLE, scope: 'Tenant' }
		});
		await expect(load(mockLoadEvent(['platform.roles.view']))).rejects.toMatchObject({
			status: 404
		});
	});

	it('keeps historical roles and permission groups out of the editor', async () => {
		mockApi();
		const response = { ok: true, status: 200 };
		mockGet
			.mockResolvedValueOnce({ response, data: ROLE })
			.mockResolvedValueOnce({
				response,
				data: [
					...PERMISSION_GROUPS,
					{ category: 'Legacy', scope: 'Tenant', permissions: ['users.view'] }
				]
			})
			.mockResolvedValueOnce({ response, data: [...ROLES, { name: 'Legacy', scope: 'Tenant' }] });
		expect(await load(mockLoadEvent(['platform.roles.view']))).toMatchObject({
			roles: ROLES,
			permissionGroups: PERMISSION_GROUPS
		});
	});

	it('renders without the authority when it fails to load', async () => {
		mockApi({ '/api/v1/admin/roles/authority': 500 });
		const result = await load(mockLoadEvent(['platform.roles.view']));

		expect(result).toMatchObject({
			role: ROLE,
			roles: ROLES,
			rolesLoadFailed: false,
			authority: null
		});
		expect(console.warn).toHaveBeenCalledWith(expect.stringContaining('role authority'));
	});

	it('renders without the roles list when it fails to load', async () => {
		mockApi({ '/api/v1/admin/roles': 500 });
		const result = await load(mockLoadEvent(['platform.roles.view']));

		expect(result).toMatchObject({
			role: ROLE,
			roles: [],
			rolesLoadFailed: true,
			authority: AUTHORITY
		});
		expect(console.warn).toHaveBeenCalledWith(expect.stringContaining('roles list'));
	});

	it('renders without permission editing when the permissions fail to load', async () => {
		mockApi({ '/api/v1/admin/permissions': 503 });
		const result = await load(mockLoadEvent(['platform.roles.view']));

		expect(result).toMatchObject({ permissionGroups: [], permissionsLoadFailed: true });
	});

	it('warns and locks dependent controls for successful secondary responses without bodies', async () => {
		mockApi({}, [
			'/api/v1/admin/roles',
			'/api/v1/admin/roles/authority',
			'/api/v1/admin/permissions'
		]);
		const result = await load(mockLoadEvent(['platform.roles.view']));
		expect(result).toEqual({
			role: ROLE,
			roles: [],
			rolesLoadFailed: true,
			authority: null,
			permissionGroups: [],
			permissionsLoadFailed: true
		});
	});

	it('fails the page when the role itself fails to load', async () => {
		mockApi({ '/api/v1/admin/roles/{id}': 404 });
		try {
			await load(mockLoadEvent(['platform.roles.view']));
			expect.fail('Expected an error to be thrown');
		} catch (e) {
			expect(isHttpError(e)).toBe(true);
			if (isHttpError(e)) expect(e.status).toBe(404);
		}
	});

	it('fails the page when the role answers without a body', async () => {
		mockApi({}, ['/api/v1/admin/roles/{id}']);
		try {
			await load(mockLoadEvent(['platform.roles.view']));
			expect.fail('Expected an error to be thrown');
		} catch (e) {
			expect(isHttpError(e)).toBe(true);
			if (isHttpError(e)) expect(e.status).toBe(500);
		}
	});
});
