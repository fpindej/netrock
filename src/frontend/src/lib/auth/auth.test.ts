import { describe, expect, it, vi } from 'vitest';
import { goto } from '$app/navigation';
import { browserClient } from '#lib/api';
import { loadFormEdits, saveFormEdits } from '#lib/utils';
import { getUser, logout } from './auth';

const ORIGIN = 'http://localhost';

/** Creates a JSON response with the given body and status. */
function jsonResponse(body: unknown, status = 200): Response {
	return new Response(JSON.stringify(body), {
		status,
		headers: { 'Content-Type': 'application/json' }
	});
}

/** Creates a non-JSON response with the given status. */
function emptyResponse(status: number): Response {
	return new Response(null, { status });
}

/** The 401 the backend emits from its authorization challenge (missing/expired access token). */
function challengeResponse(): Response {
	return new Response(JSON.stringify({ status: 401, code: 'auth_not_authenticated' }), {
		status: 401,
		headers: { 'Content-Type': 'application/problem+json' }
	});
}

/** Minimal user payload matching `UserResponse`. */
const MOCK_USER = {
	id: '00000000-0000-0000-0000-000000000001',
	username: 'test@example.com',
	email: 'test@example.com',
	firstName: 'Test',
	lastName: 'User',
	roles: ['User'],
	permissions: [],
	emailConfirmed: true
};

describe('getUser', () => {
	// ── Basic response handling (no refresh involved) ───────────────

	it('200 with user data - returns { user, error: null }', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(jsonResponse(MOCK_USER));

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: MOCK_USER, error: null });
	});

	it('401 - returns { user: null, error: null }', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		// Initial request returns the challenge 401
		fetchFn.mockResolvedValueOnce(challengeResponse());
		// Middleware triggers refresh - refresh also fails with 401
		fetchFn.mockResolvedValueOnce(emptyResponse(401));

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: null, error: null });
	});

	it('403 - returns { user: null, error: null }', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(emptyResponse(403));

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: null, error: null });
	});

	it('5xx - returns { user: null, error: backend_unavailable }', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(emptyResponse(500));

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: null, error: 'backend_unavailable' });
	});

	it('network error - returns { user: null, error: backend_unavailable }', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockRejectedValueOnce(new TypeError('Failed to fetch'));

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: null, error: 'backend_unavailable' });
	});

	// ── Server-side refresh integration (middleware wired) ──────────

	it('401 → refresh succeeds → retry returns user', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		// 1. Initial GET /api/users/me → challenge 401
		fetchFn.mockResolvedValueOnce(challengeResponse());
		// 2. Middleware POSTs /api/auth/refresh → 200 (refresh succeeds)
		fetchFn.mockResolvedValueOnce(emptyResponse(200));
		// 3. Middleware retries GET /api/users/me → 200 with user data
		fetchFn.mockResolvedValueOnce(jsonResponse(MOCK_USER));

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: MOCK_USER, error: null });
		expect(fetchFn).toHaveBeenCalledTimes(3);
	});

	it('401 → refresh fails → returns { user: null, error: null }', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		// 1. Initial GET /api/users/me → challenge 401
		fetchFn.mockResolvedValueOnce(challengeResponse());
		// 2. Middleware POSTs /api/auth/refresh → 401 (refresh fails)
		fetchFn.mockResolvedValueOnce(emptyResponse(401));
		// Middleware returns undefined → original 401 passes through

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: null, error: null });
		expect(fetchFn).toHaveBeenCalledTimes(2);
	});

	it('401 → refresh succeeds → retry carries refreshed cookies, not the stale header', async () => {
		// Mimics SvelteKit's server fetch: it mutates a passed Request by writing
		// a `cookie` header, and an explicit header beats the cookie store.
		let cookieStore = 'access_token=stale';
		const sent: Request[] = [];
		const fetchFn = vi.fn<typeof fetch>(async (input, init) => {
			const request = input instanceof Request ? input : new Request(String(input), init);
			request.headers.set('cookie', request.headers.get('cookie') ?? cookieStore);
			sent.push(request);

			if (new URL(request.url).pathname === '/api/auth/refresh') {
				cookieStore = 'access_token=fresh';
				return emptyResponse(200);
			}
			return request.headers.get('cookie') === 'access_token=fresh'
				? jsonResponse(MOCK_USER)
				: challengeResponse();
		});

		const result = await getUser(fetchFn, ORIGIN);

		expect(result).toEqual({ user: MOCK_USER, error: null });
		expect(sent).toHaveLength(3);
		expect(sent[2]).not.toBe(sent[0]);
	});
});

describe('logout', () => {
	const scope = { userId: MOCK_USER.id };
	const edits = { bio: { base: '', value: 'New' } };

	it('removes unsaved form edits even when the request fails', async () => {
		vi.spyOn(console, 'warn').mockImplementation(() => {});
		vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('offline'));
		saveFormEdits('profile', scope, edits);

		await logout();

		expect(loadFormEdits('profile', scope)).toEqual({});
	});

	it('removes edits a still open form keeps while signing out', async () => {
		vi.spyOn(browserClient, 'POST').mockResolvedValue({} as never);
		vi.mocked(goto).mockImplementation(() => {
			saveFormEdits('profile', scope, edits);
			return Promise.resolve();
		});

		await logout();

		expect(loadFormEdits('profile', scope)).toEqual({});
	});
});
