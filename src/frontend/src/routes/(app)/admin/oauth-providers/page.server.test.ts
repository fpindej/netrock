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

const PROVIDERS = [
	{
		provider: 'GitHub',
		displayName: 'GitHub',
		isEnabled: true,
		hasClientSecret: true,
		source: 'Database'
	}
];

/** Builds a load event for the OAuth providers page with the given caller permissions. */
function mockLoadEvent(permissions: string[]) {
	return createMockLoadEvent({
		route: { id: '/(app)/admin/oauth-providers' },
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } }),
		url: new URL('http://localhost/admin/oauth-providers')
	}) as unknown as LoadEvent;
}

/** Answers the GET with the given status, with its data when ok unless `empty` drops the body. */
function mockApi(status: number, empty = false) {
	const ok = status >= 200 && status < 300;
	mockGet.mockResolvedValue({
		response: { ok, status },
		data: ok && !empty ? PROVIDERS : undefined,
		error: ok ? undefined : { title: 'Failed' }
	});
}

/** Runs the load and returns the HTTP error status it fails with. */
async function failedStatus(): Promise<number | undefined> {
	try {
		await load(mockLoadEvent(['oauth_providers.view']));
		expect.fail('Expected an error to be thrown');
	} catch (e) {
		expect(isHttpError(e)).toBe(true);
		return isHttpError(e) ? e.status : undefined;
	}
}

describe('admin OAuth providers page server load', () => {
	beforeEach(() => {
		mockGet.mockReset();
	});

	it('redirects a caller without oauth_providers.view to the dashboard', async () => {
		mockApi(200);
		try {
			await load(mockLoadEvent([]));
			expect.fail('Expected redirect to be thrown');
		} catch (e) {
			expect(isRedirect(e)).toBe(true);
		}
		expect(mockGet).not.toHaveBeenCalled();
	});

	it('never serializes additional credential fields into page data', async () => {
		mockGet.mockResolvedValue({
			response: { ok: true },
			data: [{ ...PROVIDERS[0], clientSecret: 'synthetic', accessToken: 'synthetic' }]
		});
		const result = await load(mockLoadEvent(['oauth_providers.view']));

		expect(result).toEqual({ providers: PROVIDERS });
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
