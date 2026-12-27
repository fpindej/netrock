import { beforeEach, describe, expect, it, vi } from 'vitest';
import { isHttpError, isRedirect } from '@sveltejs/kit';
import { MOCK_USER, createMockLoadEvent } from '../../../../test-utils';

/** Mock API client - every GET is answered by `mockGet`. */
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

const USERS = {
	items: [],
	totalCount: 0,
	pageNumber: 1,
	pageSize: 10,
	totalPages: 0,
	hasPreviousPage: false,
	hasNextPage: false
};

function mockLoadEvent(permissions: string[], search = '') {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/users' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL(`http://localhost/admin/users${search}`)
	}) as unknown as LoadEvent;
}

/** Answers the GET with the given status, with its data when ok unless `empty` drops the body. */
function mockApi(status: number, empty = false) {
	const ok = status >= 200 && status < 300;
	mockGet.mockResolvedValue({
		response: { ok, status },
		data: ok && !empty ? USERS : undefined,
		error: ok ? undefined : { title: 'Failed' }
	});
}

/** Runs the load and returns the HTTP error status it fails with. */
async function failedStatus(): Promise<number | undefined> {
	try {
		await load(mockLoadEvent(['platform.users.view']));
		expect.fail('Expected an error to be thrown');
	} catch (e) {
		expect(isHttpError(e)).toBe(true);
		return isHttpError(e) ? e.status : undefined;
	}
}

describe('admin users page server load', () => {
	beforeEach(() => {
		mockGet.mockReset();
	});

	it('redirects a caller without platform.users.view to the dashboard', async () => {
		mockApi(200);
		try {
			await load(mockLoadEvent([]));
			expect.fail('Expected redirect to be thrown');
		} catch (e) {
			expect(isRedirect(e)).toBe(true);
		}
		expect(mockGet).not.toHaveBeenCalled();
	});

	it('loads the users page', async () => {
		mockApi(200);
		const result = await load(mockLoadEvent(['platform.users.view']));

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/users', {
			params: { query: { pageNumber: 1, pageSize: 10, search: undefined } }
		});
		expect(result).toEqual({ users: USERS, pending: false, search: '' });
	});

	it('forwards the paging and search from the query', async () => {
		mockApi(200);
		const result = await load(
			mockLoadEvent(['platform.users.view'], '?page=2&pageSize=25&search=foo')
		);

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/users', {
			params: { query: { pageNumber: 2, pageSize: 25, search: 'foo' } }
		});
		expect(result).toEqual({ users: USERS, pending: false, search: 'foo' });
	});

	it('keeps the pending filter when searching on a later page', async () => {
		mockApi(200);
		const result = await load(
			mockLoadEvent(['platform.users.view'], '?pending=true&page=2&search=Ada')
		);
		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/users', {
			params: {
				query: { pageNumber: 2, pageSize: 10, search: 'Ada', pendingInvitationsOnly: true }
			}
		});
		expect(result).toMatchObject({ pending: true });
	});
	it('fails the page with the API status', async () => {
		mockApi(503);
		expect(await failedStatus()).toBe(503);
	});

	it('fails the page when the API answers without a body', async () => {
		mockApi(200, true);
		expect(await failedStatus()).toBe(500);
	});
});
