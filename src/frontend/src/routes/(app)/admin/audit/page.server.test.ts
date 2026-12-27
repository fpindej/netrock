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

const ACTOR = '3f2504e0-4f89-11d3-9a0c-0305e82c3301';

const PAGE = {
	items: [],
	totalCount: 0,
	pageNumber: 1,
	pageSize: 20,
	totalPages: 0,
	hasPreviousPage: false,
	hasNextPage: false
};

/** Builds a load event for the audit page with the given caller permissions and query. */
function mockLoadEvent(permissions: string[], search = '') {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/audit' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL(`http://localhost/admin/audit${search}`)
	}) as unknown as LoadEvent;
}

/** Answers the GET with the given status, with its data when ok unless `empty` drops the body. */
function mockApi(status: number, empty = false) {
	const ok = status >= 200 && status < 300;
	mockGet.mockResolvedValue({
		response: { ok, status },
		data: ok && !empty ? PAGE : undefined,
		error: ok ? undefined : { title: 'Failed' }
	});
}

/** Runs the load and returns the HTTP error status it fails with. */
async function failedStatus(): Promise<number | undefined> {
	try {
		await load(mockLoadEvent(['audit.view']));
		expect.fail('Expected an error to be thrown');
	} catch (e) {
		expect(isHttpError(e)).toBe(true);
		return isHttpError(e) ? e.status : undefined;
	}
}

describe('admin audit page server load', () => {
	beforeEach(() => {
		mockGet.mockReset();
	});

	it.each([[[]], [['platform.users.view', 'platform.users.view_pii']]])(
		'redirects a caller without audit.view (%j) to the dashboard',
		async (permissions) => {
			mockApi(200);
			try {
				await load(mockLoadEvent(permissions));
				expect.fail('Expected redirect to be thrown');
			} catch (e) {
				expect(isRedirect(e)).toBe(true);
			}
			expect(mockGet).not.toHaveBeenCalled();
		}
	);

	it('loads the first page without filters', async () => {
		mockApi(200);
		const result = await load(mockLoadEvent(['audit.view']));

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/audit', {
			params: { query: expect.objectContaining({ pageNumber: 1, pageSize: 20 }) }
		});
		expect(result).toMatchObject({ events: PAGE, filters: { action: '', actor: '' } });
	});

	it('sends the URL filters and page to the API', async () => {
		mockApi(200);
		await load(
			mockLoadEvent(
				['audit.view'],
				`?actor=${ACTOR}&action=AdminDeleteRole&targetType=Role&from=2026-01-01&to=2026-01-02&page=2`
			)
		);

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/audit', {
			params: {
				query: {
					actorUserId: ACTOR,
					action: 'AdminDeleteRole',
					targetEntityType: 'Role',
					targetEntityId: undefined,
					from: '2026-01-01T00:00:00.000Z',
					to: '2026-01-02T23:59:59.999999Z',
					pageNumber: 2,
					pageSize: 20
				}
			}
		});
	});

	it('drops malformed URL filters instead of failing the page', async () => {
		mockApi(200);
		await load(mockLoadEvent(['audit.view'], '?actor=bob&action=Nope&page=zero'));

		expect(mockGet).toHaveBeenCalledWith('/api/v1/admin/audit', {
			params: {
				query: expect.objectContaining({
					actorUserId: undefined,
					action: undefined,
					pageNumber: 1
				})
			}
		});
	});

	it('skips the API for a reversed range and returns an empty page', async () => {
		mockApi(200);
		const result = await load(
			mockLoadEvent(['audit.view'], '?from=2026-02-01&to=2026-01-01&page=3')
		);

		expect(mockGet).not.toHaveBeenCalled();
		expect(result).toMatchObject({
			events: { items: [], totalCount: 0, totalPages: 0 },
			filters: { from: '2026-02-01', to: '2026-01-01' }
		});
	});

	it('fails the page with the API status', async () => {
		mockApi(403);
		expect(await failedStatus()).toBe(403);
	});

	it.each(['network', 'empty', 'server'])(
		'retains the filters without a false zero count on %s failure',
		async (failure) => {
			if (failure === 'network') mockGet.mockRejectedValue(new TypeError('offline'));
			else mockApi(failure === 'empty' ? 200 : 500, true);
			expect(await load(mockLoadEvent(['audit.view'], '?action=Logout&page=3'))).toMatchObject({
				events: null,
				filters: { action: 'Logout' }
			});
		}
	);
});
