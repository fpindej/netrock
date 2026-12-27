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

const ADMIN_USER = { id: 'target', username: 'target@example.com', roles: ['User'] };
const ASSIGNMENT = {
	relation: 'CallerOutranks',
	callerRank: 200,
	targetRank: 100,
	targetHighestRoles: [{ id: 'role-user', name: 'User' }],
	canManage: false,
	canAssignRoles: true,
	canManageTwoFactor: false,
	canViewAuditTrail: true,
	currentRoles: [],
	assignableRoles: []
};

/** Builds a load event for the user detail page with the given caller permissions. */
function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/users/[id]' },
		params: { id: 'target' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/admin/users/target')
	}) as unknown as LoadEvent;
}

/**
 * Answers the user GET and the role-assignment GET with the given statuses; `userEmpty` answers
 * the user GET without a body.
 */
function mockApi({ userStatus = 200, assignmentStatus = 200, userEmpty = false } = {}) {
	mockGet.mockImplementation((path: string) => {
		const user = path === '/api/v1/admin/users/{id}';
		const status = user ? userStatus : assignmentStatus;
		const ok = status >= 200 && status < 300;
		const hasBody = ok && status !== 204 && (!user || !userEmpty);
		return Promise.resolve({
			response: { ok, status },
			data: hasBody ? (user ? ADMIN_USER : ASSIGNMENT) : undefined,
			error: ok ? undefined : { status, detail: 'Failed' }
		});
	});
}

describe('admin user detail page server load', () => {
	beforeEach(() => {
		mockGet.mockReset();
		vi.spyOn(console, 'warn').mockImplementation(() => {});
	});

	it('redirects a caller without platform.users.view to the dashboard', async () => {
		mockApi();
		try {
			await load(mockLoadEvent([]));
			expect.fail('Expected redirect to be thrown');
		} catch (e) {
			expect(isRedirect(e)).toBe(true);
			if (isRedirect(e)) expect(e.location).toBe('/dashboard');
		}
		expect(mockGet).not.toHaveBeenCalled();
	});

	it('loads the user and the role assignment, and never the roles list', async () => {
		mockApi();
		const result = await load(mockLoadEvent(['platform.users.view']));

		const params = { params: { path: { id: 'target' } } };
		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/users/{id}', params);
		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/users/{id}/role-assignment', params);
		expect(mockGet).not.toHaveBeenCalledWith('/api/v1/admin/roles');
		expect(result).toEqual({
			adminUser: ADMIN_USER,
			assignment: ASSIGNMENT
		});
	});

	it('loads the assignment for a caller with platform.users.assign_roles but without platform.roles.view', async () => {
		mockApi();
		const result = await load(
			mockLoadEvent(['platform.users.view', 'platform.users.assign_roles'])
		);

		expect(mockGet).toHaveBeenCalledTimes(2);
		expect(result).toEqual({ adminUser: ADMIN_USER, assignment: ASSIGNMENT });
	});

	it('retains the account without actions when the assignment request rejects', async () => {
		mockGet
			.mockResolvedValueOnce({ response: { ok: true }, data: ADMIN_USER })
			.mockRejectedValueOnce(new TypeError('offline'));
		expect(await load(mockLoadEvent(['platform.users.view']))).toEqual({
			adminUser: ADMIN_USER,
			assignment: null
		});
	});

	it('flags a failed role-assignment request without failing the page', async () => {
		mockApi({ assignmentStatus: 500 });
		const result = await load(mockLoadEvent(['platform.users.view']));

		expect(result).toEqual({
			adminUser: ADMIN_USER,
			assignment: null
		});
	});

	it('keeps the user when the assignment response has no content', async () => {
		mockApi({ assignmentStatus: 204 });
		const result = await load(mockLoadEvent(['platform.users.view']));
		expect(result).toEqual({ adminUser: ADMIN_USER, assignment: null });
	});

	it('fails the page with the user request status', async () => {
		mockApi({ userStatus: 404 });
		try {
			await load(mockLoadEvent(['platform.users.view']));
			expect.fail('Expected an error to be thrown');
		} catch (e) {
			expect(isHttpError(e)).toBe(true);
			if (isHttpError(e)) expect(e.status).toBe(404);
		}
	});

	it('fails the page when the user answers without a body', async () => {
		mockApi({ userEmpty: true });
		try {
			await load(mockLoadEvent(['platform.users.view']));
			expect.fail('Expected an error to be thrown');
		} catch (e) {
			expect(isHttpError(e)).toBe(true);
			if (isHttpError(e)) expect(e.status).toBe(500);
		}
	});
});

describe('operator recovery', () => {
	const permissions = ['platform.users.view', 'platform_operators.recover'];
	const incident = { userId: 'target', lockId: 'lock', lockedAt: '2026-10-10T12:00:00Z' };
	beforeEach(() => {
		mockGet.mockReset();
	});

	function lockedAccount(requiresOperatorRecovery = true, canManage = false) {
		mockGet
			.mockResolvedValueOnce({
				response: { ok: true },
				data: { ...ADMIN_USER, isLockedOut: true, requiresOperatorRecovery }
			})
			.mockResolvedValueOnce({ response: { ok: true }, data: { ...ASSIGNMENT, canManage } });
	}

	it('does not request recovery for a temporary sign-in throttle or an ordinary lock', async () => {
		lockedAccount(false);
		expect(await load(mockLoadEvent(permissions))).toMatchObject({ recovery: undefined });
		expect(mockGet).toHaveBeenCalledTimes(2);
	});

	it.each([{ response: { ok: true }, data: [] }, { response: { ok: false, status: 500 } }])(
		'does not offer an ordinary unlock when evidence is unavailable ($response.ok)',
		async (result) => {
			lockedAccount(true, true);
			mockGet.mockResolvedValueOnce(result);
			expect(await load(mockLoadEvent(permissions))).toMatchObject({ recovery: 'unavailable' });
		}
	);

	it('sends only this operator’s incident to the browser', async () => {
		lockedAccount();
		mockGet.mockResolvedValueOnce({
			response: { ok: true },
			data: [{ ...incident, userId: 'other', lockId: 'private' }, incident]
		});
		const data = await load(mockLoadEvent(permissions));
		expect(data).toMatchObject({ recovery: incident });
		expect(JSON.stringify(data)).not.toContain('private');
	});

	it('does not request operator incidents for ordinary administrators', async () => {
		lockedAccount();
		const data = await load(mockLoadEvent(['platform.users.view', 'platform.users.manage']));
		expect(data).toMatchObject({ recovery: undefined });
		expect(mockGet).toHaveBeenCalledTimes(2);
	});

	it.each([
		['operator_recovery_reauthentication_required', 'signIn'],
		['operator_recovery_not_eligible', undefined]
	])('handles %s without offering an unlock', async (code, expected) => {
		lockedAccount();
		mockGet.mockResolvedValueOnce({ response: { ok: false, status: 403 }, error: { code } });
		expect(await load(mockLoadEvent(permissions))).toMatchObject({ recovery: expected });
	});
});
