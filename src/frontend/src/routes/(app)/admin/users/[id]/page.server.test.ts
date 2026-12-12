import { beforeEach, describe, expect, it, vi } from 'vitest';
import { isRedirect } from '@sveltejs/kit';
import { MOCK_USER, createMockLoadEvent } from '../../../../../test-utils';

/** Mock API client - every GET is answered by `mockGet`, keyed on the path. */
const mockGet = vi.fn();
vi.mock('$lib/api', async (importOriginal) => {
	const actual = await importOriginal<typeof import('$lib/api')>();
	return {
		...actual,
		createApiClient: () => ({ GET: (...args: unknown[]) => mockGet(...args) })
	};
});

// Import AFTER mocks are set up
const { load } = await import('./+page.server');

type LoadEvent = Parameters<typeof load>[0];

const ADMIN_USER = { id: 'target', username: 'target@example.com', roles: ['User'] };
const ROLES = [{ id: 'role-user', name: 'User', rank: 100 }];

/** Builds a load event for the user detail page with the given caller permissions. */
function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/users/[id]' },
		params: { id: 'target' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/admin/users/target')
	}) as unknown as LoadEvent;
}

/** Answers the user detail GET with the target and the roles GET with the given status. */
function mockApi(rolesStatus = 200) {
	mockGet.mockImplementation((path: string) => {
		if (path === '/api/v1/admin/users/{id}') {
			return Promise.resolve({ response: { ok: true, status: 200 }, data: ADMIN_USER });
		}
		const ok = rolesStatus >= 200 && rolesStatus < 300;
		return Promise.resolve({
			response: { ok, status: rolesStatus },
			data: ok ? ROLES : undefined
		});
	});
}

describe('admin user detail page server load', () => {
	beforeEach(() => {
		vi.spyOn(console, 'warn').mockImplementation(() => {});
	});

	it('redirects a caller without users.view to the dashboard', async () => {
		mockApi();
		try {
			await load(mockLoadEvent([]));
			expect.fail('Expected redirect to be thrown');
		} catch (e) {
			expect(isRedirect(e)).toBe(true);
			if (isRedirect(e)) expect(e.location).toBe('/dashboard');
		}
	});

	it('skips the roles request when the caller lacks roles.view', async () => {
		mockApi();
		const result = await load(mockLoadEvent(['users.view']));

		expect(mockGet).toHaveBeenCalledTimes(1);
		expect(mockGet).not.toHaveBeenCalledWith('/api/v1/admin/roles');
		expect(result).toEqual({
			adminUser: ADMIN_USER,
			roles: [],
			rolesLoaded: false,
			rolesLoadFailed: false
		});
	});

	it('loads the roles when the caller holds roles.view', async () => {
		mockApi();
		const result = await load(mockLoadEvent(['users.view', 'roles.view']));

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/roles');
		expect(result).toEqual({
			adminUser: ADMIN_USER,
			roles: ROLES,
			rolesLoaded: true,
			rolesLoadFailed: false
		});
	});

	it('flags a failed roles request without failing the page', async () => {
		mockApi(500);
		const result = await load(mockLoadEvent(['users.view', 'roles.view']));

		expect(result).toEqual({
			adminUser: ADMIN_USER,
			roles: [],
			rolesLoaded: false,
			rolesLoadFailed: true
		});
	});
});
