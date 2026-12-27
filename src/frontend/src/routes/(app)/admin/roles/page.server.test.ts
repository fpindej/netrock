import { beforeEach, describe, expect, it, vi } from 'vitest';
import { isHttpError, isRedirect } from '@sveltejs/kit';
import { MOCK_USER, createMockLoadEvent } from '../../../../test-utils';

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

const ROLES = [{ id: 'role-user', name: 'User', rank: 100, scope: 'Platform' }];
const AUTHORITY = { rank: 100, highestRoles: [], canManageRoles: false, tenantRankCeiling: 300 };

/** Builds a load event for the roles page with the given caller permissions. */
function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/roles' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/admin/roles')
	}) as unknown as LoadEvent;
}

/** Answers the roles and authority GETs with the given statuses; `rolesEmpty` drops the roles body. */
function mockApi(rolesStatus = 200, authorityStatus = 200, rolesEmpty = false) {
	mockGet.mockImplementation((path: string) => {
		const isAuthority = path === '/api/v1/admin/roles/authority';
		const status = isAuthority ? authorityStatus : rolesStatus;
		const ok = status >= 200 && status < 300;
		const hasBody = ok && status !== 204 && (isAuthority || !rolesEmpty);
		return Promise.resolve({
			response: { ok, status },
			data: hasBody ? (isAuthority ? AUTHORITY : ROLES) : undefined,
			error: ok ? undefined : { detail: 'Failed' }
		});
	});
}

describe('admin roles page server load', () => {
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
		}
		expect(mockGet).not.toHaveBeenCalled();
	});

	it('loads the roles and the caller authority together', async () => {
		mockApi();
		const result = await load(mockLoadEvent(['platform.roles.view']));

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/roles');
		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/roles/authority');
		expect(result).toEqual({ roles: ROLES, authority: AUTHORITY, authorityLoadFailed: false });
	});

	it('excludes historical and unknown roles from page data', async () => {
		mockApi();
		mockGet.mockResolvedValueOnce({
			response: { ok: true, status: 200 },
			data: [...ROLES, { id: 'legacy', scope: 'Tenant' }, { id: 'missing' }]
		});
		const current = { id: 'role-user', name: 'User' };
		mockGet.mockResolvedValueOnce({
			response: { ok: true, status: 200 },
			data: { ...AUTHORITY, highestRoles: [current, { id: 'legacy', name: 'Legacy' }] }
		});
		expect(await load(mockLoadEvent(['platform.roles.view']))).toMatchObject({
			roles: ROLES,
			authority: { highestRoles: [current] }
		});
	});

	it('still renders the roles when the authority fails to load', async () => {
		mockApi(200, 500);
		const result = await load(mockLoadEvent(['platform.roles.view']));

		expect(result).toEqual({ roles: ROLES, authority: null, authorityLoadFailed: true });
		expect(console.warn).toHaveBeenCalledOnce();
	});

	it('warns about missing authority for a successful response without content', async () => {
		mockApi(200, 204);
		const result = await load(mockLoadEvent(['platform.roles.view']));
		expect(result).toEqual({ roles: ROLES, authority: null, authorityLoadFailed: true });
	});

	it('fails the page when the roles list fails to load', async () => {
		mockApi(503, 200);
		try {
			await load(mockLoadEvent(['platform.roles.view']));
			expect.fail('Expected an error to be thrown');
		} catch (e) {
			expect(isHttpError(e)).toBe(true);
			if (isHttpError(e)) expect(e.status).toBe(503);
		}
	});

	it('fails the page when the roles list answers without a body', async () => {
		mockApi(200, 200, true);
		try {
			await load(mockLoadEvent(['platform.roles.view']));
			expect.fail('Expected an error to be thrown');
		} catch (e) {
			expect(isHttpError(e)).toBe(true);
			if (isHttpError(e)) expect(e.status).toBe(500);
		}
	});
});
