import type { MergedOptions, Middleware } from 'openapi-fetch';
import { describe, expect, it, vi } from 'vitest';
import { createApiClient } from '#lib/api/client.ts';
import { createAuthMiddleware } from './middleware';

function mockResponse(status: number): Response {
	return new Response(null, { status });
}

/** A ProblemDetails response carrying the given stable error `code`. */
function problemResponse(status: number, code: string): Response {
	return new Response(JSON.stringify({ status, code, title: 'Unauthorized' }), {
		status,
		headers: { 'Content-Type': 'application/problem+json' }
	});
}

/** The 401 the backend emits from its authorization challenge (missing/expired access token). */
function challengeResponse(): Response {
	return problemResponse(401, 'auth_not_authenticated');
}

function mockRequest(url: string, method = 'GET', body?: BodyInit): Request {
	return new Request(url, { method, body });
}

/**
 * A fresh per-call options object. openapi-fetch creates (and freezes) one per
 * request and passes the same object to every hook; the middleware keys its
 * pristine-request store by it.
 */
function newOptions(): MergedOptions {
	return Object.freeze({}) as MergedOptions;
}

/** Builds the callback params openapi-fetch passes to middleware, stubbing fields the middleware never reads. */
function callbackParams(request: Request, options: MergedOptions) {
	return { request, schemaPath: '', params: {}, id: '', options };
}

/**
 * Drives a request through the middleware the way openapi-fetch does:
 * `onRequest` (before sending) followed by `onResponse`, sharing one options object.
 */
async function run(mw: Middleware, request: Request, response: Response) {
	const options = newOptions();
	await mw.onRequest!(callbackParams(request, options));
	return mw.onResponse!({ ...callbackParams(request, options), response });
}

/** Returns the Request passed to the n-th (1-based) call of a fetch mock. */
function requestOfCall(fetchFn: ReturnType<typeof vi.fn<typeof fetch>>, n: number): Request {
	const input = fetchFn.mock.calls[n - 1]?.[0];
	if (!(input instanceof Request)) {
		throw new Error(`fetch call ${n} was not made with a Request`);
	}
	return input;
}

/** Expected shape of the refresh fetch call. */
const REFRESH_INIT = { method: 'POST', credentials: 'same-origin' };

describe('createAuthMiddleware', () => {
	// ── Pass-through ────────────────────────────────────────────────

	it('non-401 response - returns undefined', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		const mw = createAuthMiddleware(fetchFn, '');

		const result = await run(mw, mockRequest('http://localhost/api/users'), mockResponse(200));

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
	});

	it('401 on refresh endpoint - returns undefined', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		const onAuthFailure = vi.fn();
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const result = await run(
			mw,
			mockRequest('http://localhost/api/auth/refresh', 'POST'),
			challengeResponse()
		);

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
		expect(onAuthFailure).not.toHaveBeenCalled();
	});

	it('401 on path containing refresh substring - triggers refresh normally', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // retry

		const mw = createAuthMiddleware(fetchFn, '');

		const result = await run(
			mw,
			mockRequest('http://localhost/api/auth/refresh-tokens'),
			challengeResponse()
		);

		// Must NOT be treated as the refresh endpoint itself
		expect(fetchFn).toHaveBeenCalledTimes(2);
		expect(result).toBeInstanceOf(Response);
	});

	// ── Challenge detection ─────────────────────────────────────────

	it.each([
		['auth_login_invalid_credentials', 'http://localhost/api/auth/login', 'POST'],
		['two_factor_invalid_code', 'http://localhost/api/auth/login/2fa', 'POST'],
		['auth_token_missing', 'http://localhost/api/auth/other', 'POST'],
		['auth_login_invalid_credentials', 'http://localhost/api/users', 'GET'],
		['user_not_authenticated', 'http://localhost/api/users/me', 'PATCH'],
		['auth_user_not_found', 'http://localhost/api/auth/password/change', 'POST'],
		['auth_user_not_found', 'http://localhost/api/auth/email/resend-verification', 'POST'],
		['auth_user_not_found', 'http://localhost/api/auth/two-factor/login', 'POST']
	])('business 401 (%s) on %s - no refresh, no retry', async (code, url, method) => {
		const fetchFn = vi.fn<typeof fetch>();
		const onAuthFailure = vi.fn();
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const original = problemResponse(401, code);
		const result = await run(mw, mockRequest(url, method), original);

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
		expect(onAuthFailure).not.toHaveBeenCalled();
		// The original body must remain readable for the caller's error handling.
		await expect(original.json()).resolves.toMatchObject({ code });
	});

	it('401 with empty body - no refresh', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		const mw = createAuthMiddleware(fetchFn, '');

		const result = await run(mw, mockRequest('http://localhost/api/users'), mockResponse(401));

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
	});

	it('401 with non-JSON body - no refresh', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		const mw = createAuthMiddleware(fetchFn, '');

		const result = await run(
			mw,
			mockRequest('http://localhost/api/users'),
			new Response('Unauthorized', { status: 401 })
		);

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
	});

	// ── Successful refresh - replay ─────────────────────────────────

	it.each(['GET', 'HEAD', 'OPTIONS'])(
		'challenge 401 + successful refresh + %s - retries with a fresh Request',
		async (method) => {
			const retryResponse = mockResponse(200);
			const fetchFn = vi.fn<typeof fetch>();
			fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
			fetchFn.mockResolvedValueOnce(retryResponse); // retry

			const mw = createAuthMiddleware(fetchFn, '');

			const originalRequest = mockRequest('http://localhost/api/users', method);
			// HEAD responses carry no body, so the 401 cannot expose its code.
			const unauthorized = method === 'HEAD' ? mockResponse(401) : challengeResponse();
			const result = await run(mw, originalRequest, unauthorized);

			expect(fetchFn).toHaveBeenCalledTimes(2);
			const retried = requestOfCall(fetchFn, 2);
			expect(retried).not.toBe(originalRequest);
			expect(retried.url).toBe(originalRequest.url);
			expect(retried.method).toBe(method);
			expect(result).toBe(retryResponse);
		}
	);

	it.each(['POST', 'PUT', 'PATCH', 'DELETE'])(
		'challenge 401 + successful refresh + %s - retries mutation with body preserved',
		async (method) => {
			const retryResponse = mockResponse(200);
			const fetchFn = vi.fn<typeof fetch>();
			fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
			fetchFn.mockResolvedValueOnce(retryResponse); // retry

			const mw = createAuthMiddleware(fetchFn, '');

			const payload = JSON.stringify({ firstName: 'Ada' });
			const originalRequest = new Request('http://localhost/api/users/me', {
				method,
				body: payload,
				headers: { 'Content-Type': 'application/json' }
			});
			const options = newOptions();
			await mw.onRequest!(callbackParams(originalRequest, options));
			// The original body is consumed by the first (failed) send.
			await originalRequest.text();

			const result = await mw.onResponse!({
				...callbackParams(originalRequest, options),
				response: challengeResponse()
			});

			expect(fetchFn).toHaveBeenCalledTimes(2);
			const retried = requestOfCall(fetchFn, 2);
			expect(retried).not.toBe(originalRequest);
			expect(retried.method).toBe(method);
			expect(retried.headers.get('content-type')).toBe('application/json');
			await expect(retried.text()).resolves.toBe(payload);
			expect(result).toBe(retryResponse);
		}
	);

	it('multipart (FormData) mutation - replayed with the file intact', async () => {
		const retryResponse = mockResponse(200);
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(retryResponse); // retry

		const mw = createAuthMiddleware(fetchFn, '');

		const fd = new FormData();
		fd.append('File', new File(['avatar-bytes'], 'avatar.png', { type: 'image/png' }));
		const originalRequest = new Request('http://localhost/api/users/me/avatar', {
			method: 'PUT',
			body: fd
		});

		const options = newOptions();
		await mw.onRequest!(callbackParams(originalRequest, options));
		// The original body is consumed by the first (failed) send.
		await originalRequest.arrayBuffer();

		const result = await mw.onResponse!({
			...callbackParams(originalRequest, options),
			response: challengeResponse()
		});

		expect(result).toBe(retryResponse);
		const retried = requestOfCall(fetchFn, 2);
		expect(retried.method).toBe('PUT');
		expect(retried.headers.get('content-type')).toMatch(/^multipart\/form-data; boundary=/);
		const file = (await retried.formData()).get('File');
		expect(file).toBeInstanceOf(File);
		if (!(file instanceof File)) throw new Error('expected a File');
		expect(file.name).toBe('avatar.png');
		await expect(file.text()).resolves.toBe('avatar-bytes');
	});

	it('explicit cookie header on the outgoing request - stripped from the replay', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // retry

		const mw = createAuthMiddleware(fetchFn, '');

		const originalRequest = new Request('http://localhost/api/users', {
			headers: { cookie: 'access_token=stale', accept: 'application/json' }
		});
		await run(mw, originalRequest, challengeResponse());

		const retried = requestOfCall(fetchFn, 2);
		expect(retried.headers.has('cookie')).toBe(false);
		expect(retried.headers.get('accept')).toBe('application/json');
	});

	it('retry also returns 401 - returned as-is, no second refresh (no loop)', async () => {
		const secondChallenge = challengeResponse();
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(secondChallenge); // retry still 401

		const onAuthFailure = vi.fn();
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const result = await run(
			mw,
			mockRequest('http://localhost/api/users/me', 'PATCH', '{}'),
			challengeResponse()
		);

		expect(result).toBe(secondChallenge);
		expect(fetchFn).toHaveBeenCalledTimes(2);
		expect(onAuthFailure).not.toHaveBeenCalled();
	});

	// ── Pristine copy bookkeeping ───────────────────────────────────

	it('response without a prior onRequest - no refresh (never reuses the sent Request)', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		const mw = createAuthMiddleware(fetchFn, '');

		const request = mockRequest('http://localhost/api/users');
		const result = await mw.onResponse!({
			...callbackParams(request, newOptions()),
			response: challengeResponse()
		});

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
	});

	it('onError releases the pristine copy', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		const mw = createAuthMiddleware(fetchFn, '');

		const request = mockRequest('http://localhost/api/users');
		const options = newOptions();
		await mw.onRequest!(callbackParams(request, options));
		await mw.onError!({ ...callbackParams(request, options), error: new TypeError('network') });

		// A late response for the same call finds nothing to replay.
		const result = await mw.onResponse!({
			...callbackParams(request, options),
			response: challengeResponse()
		});

		expect(result).toBeUndefined();
		expect(fetchFn).not.toHaveBeenCalled();
	});

	it('pristine copy is consumed once - a repeated onResponse does not retry again', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // retry

		const mw = createAuthMiddleware(fetchFn, '');

		const request = mockRequest('http://localhost/api/users');
		const options = newOptions();
		await mw.onRequest!(callbackParams(request, options));
		await mw.onResponse!({ ...callbackParams(request, options), response: challengeResponse() });
		const second = await mw.onResponse!({
			...callbackParams(request, options),
			response: challengeResponse()
		});

		expect(second).toBeUndefined();
		expect(fetchFn).toHaveBeenCalledTimes(2);
	});

	// ── Refresh URL construction ────────────────────────────────────

	it('refresh uses baseUrl and retries the original URL', async () => {
		const retryResponse = mockResponse(200);
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(retryResponse); // retry

		const mw = createAuthMiddleware(fetchFn, 'http://localhost');

		const originalRequest = mockRequest('http://localhost/api/users', 'GET');
		const result = await run(mw, originalRequest, challengeResponse());

		expect(fetchFn).toHaveBeenNthCalledWith(1, 'http://localhost/api/auth/refresh', REFRESH_INIT);
		expect(requestOfCall(fetchFn, 2).url).toBe('http://localhost/api/users');
		expect(result).toBe(retryResponse);
	});

	it('baseUrl with trailing slash - normalized correctly', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // retry

		const mw = createAuthMiddleware(fetchFn, 'http://localhost/');

		await run(mw, mockRequest('http://localhost/api/users'), challengeResponse());

		expect(fetchFn).toHaveBeenNthCalledWith(1, 'http://localhost/api/auth/refresh', REFRESH_INIT);
	});

	// ── Refresh failure ─────────────────────────────────────────────

	it('refresh returns non-ok - calls onAuthFailure, no retry', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(401)); // refresh fails

		const onAuthFailure = vi.fn();
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const result = await run(
			mw,
			mockRequest('http://localhost/api/users/me', 'PATCH', '{}'),
			challengeResponse()
		);

		expect(onAuthFailure).toHaveBeenCalledOnce();
		expect(fetchFn).toHaveBeenCalledTimes(1);
		expect(result).toBeUndefined();
	});

	it('refresh network error - calls onAuthFailure', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockRejectedValueOnce(new TypeError('Failed to fetch'));

		const onAuthFailure = vi.fn();
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const result = await run(mw, mockRequest('http://localhost/api/users'), challengeResponse());

		expect(onAuthFailure).toHaveBeenCalledOnce();
		expect(result).toBeUndefined();
	});

	it('onAuthFailure not provided - does not throw', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(401)); // refresh fails

		const mw = createAuthMiddleware(fetchFn, '');

		await expect(
			run(mw, mockRequest('http://localhost/api/users'), challengeResponse())
		).resolves.toBeUndefined();
	});

	it('onAuthFailure throws synchronously - does not break middleware', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockResolvedValueOnce(mockResponse(401)); // refresh fails

		const onAuthFailure = vi.fn(() => {
			throw new Error('callback exploded');
		});
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const result = await run(mw, mockRequest('http://localhost/api/users'), challengeResponse());

		expect(onAuthFailure).toHaveBeenCalledOnce();
		expect(result).toBeUndefined();
	});

	it('onAuthFailure rejects - does not break middleware', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockRejectedValueOnce(new TypeError('Failed to fetch')); // refresh network error

		const onAuthFailure = vi.fn().mockRejectedValueOnce(new Error('async failure'));
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		const result = await run(mw, mockRequest('http://localhost/api/users'), challengeResponse());

		expect(onAuthFailure).toHaveBeenCalledOnce();
		expect(result).toBeUndefined();
	});

	// ── Deduplication and guards ────────────────────────────────────

	it('concurrent challenge 401s - single refresh, each request replayed', async () => {
		let resolveRefresh: (value: Response) => void;
		const pendingRefresh = new Promise<Response>((r) => {
			resolveRefresh = r;
		});

		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockReturnValueOnce(pendingRefresh); // single refresh (pending)
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // retry for first 401
		fetchFn.mockResolvedValueOnce(mockResponse(200)); // retry for second 401

		const mw = createAuthMiddleware(fetchFn, '');

		// Fire both 401s while refresh is still pending
		const p1 = run(mw, mockRequest('http://localhost/api/a'), challengeResponse());
		const p2 = run(mw, mockRequest('http://localhost/api/b', 'POST', '{}'), challengeResponse());

		// Let both handlers reach the shared refresh promise
		await vi.waitFor(() => expect(fetchFn).toHaveBeenCalledTimes(1));
		await new Promise((r) => setTimeout(r, 0));
		expect(fetchFn).toHaveBeenCalledTimes(1);
		expect(fetchFn).toHaveBeenNthCalledWith(1, '/api/auth/refresh', REFRESH_INIT);

		// Resolve the refresh
		resolveRefresh!(mockResponse(200));
		const [r1, r2] = await Promise.all([p1, p2]);

		// One refresh + two retries = 3 calls total
		expect(fetchFn).toHaveBeenCalledTimes(3);
		const retriedUrls = [requestOfCall(fetchFn, 2).url, requestOfCall(fetchFn, 3).url].sort();
		expect(retriedUrls).toEqual(['http://localhost/api/a', 'http://localhost/api/b']);
		expect(r1).toBeInstanceOf(Response);
		expect(r2).toBeInstanceOf(Response);
	});

	it('onAuthFailure called only once across multiple failures', async () => {
		let resolveRefresh: (value: Response) => void;
		const refreshPromise = new Promise<Response>((r) => {
			resolveRefresh = r;
		});

		const fetchFn = vi.fn<typeof fetch>();
		fetchFn.mockReturnValueOnce(refreshPromise);

		const onAuthFailure = vi.fn();
		const mw = createAuthMiddleware(fetchFn, '', onAuthFailure);

		// Fire two 401s concurrently before refresh resolves
		const p1 = run(mw, mockRequest('http://localhost/api/a'), challengeResponse());
		const p2 = run(mw, mockRequest('http://localhost/api/b'), challengeResponse());

		await vi.waitFor(() => expect(fetchFn).toHaveBeenCalledTimes(1));
		await new Promise((r) => setTimeout(r, 0));

		// Refresh fails
		resolveRefresh!(mockResponse(401));
		await Promise.all([p1, p2]);

		expect(fetchFn).toHaveBeenCalledTimes(1);
		expect(onAuthFailure).toHaveBeenCalledOnce();
	});

	it('second 401 after completed refresh cycle - triggers new refresh', async () => {
		const fetchFn = vi.fn<typeof fetch>();
		// First cycle: refresh + retry
		fetchFn.mockResolvedValueOnce(mockResponse(200));
		fetchFn.mockResolvedValueOnce(mockResponse(200));

		const mw = createAuthMiddleware(fetchFn, '');

		// First 401 - triggers first refresh cycle
		await run(mw, mockRequest('http://localhost/api/a'), challengeResponse());
		expect(fetchFn).toHaveBeenCalledTimes(2);

		// Second cycle: new refresh + retry
		fetchFn.mockResolvedValueOnce(mockResponse(200));
		fetchFn.mockResolvedValueOnce(mockResponse(200));

		const result = await run(mw, mockRequest('http://localhost/api/b'), challengeResponse());

		expect(fetchFn).toHaveBeenCalledTimes(4);
		expect(result).toBeInstanceOf(Response);
	});

	// ── End-to-end through openapi-fetch with a SvelteKit-like fetch ─

	describe('with a fetch that mutates the Request like SvelteKit server fetch', () => {
		const STALE = 'access_token=stale';
		const FRESH = 'access_token=fresh';

		interface SeenCall {
			request: Request;
			pathname: string;
			cookie: string | null;
		}

		/**
		 * Mimics SvelteKit's server-side `fetch`: it reuses a passed `Request`
		 * object and writes a `cookie` header onto it. An explicit `cookie`
		 * header already on the request wins over the cookie store (as in
		 * `get_cookie_header`). A successful refresh updates the store.
		 */
		function createSvelteKitLikeFetch(respond: (call: SeenCall) => Response | Promise<Response>) {
			let cookieStore = STALE;
			const seen: SeenCall[] = [];

			const fetchFn = vi.fn<typeof fetch>(async (input, init) => {
				const request =
					input instanceof Request ? input : new Request(new URL(String(input)), init);
				request.headers.set('cookie', request.headers.get('cookie') ?? cookieStore);

				const call: SeenCall = {
					request,
					pathname: new URL(request.url).pathname,
					cookie: request.headers.get('cookie')
				};
				seen.push(call);

				if (call.pathname === '/api/auth/refresh') {
					cookieStore = FRESH;
					return new Response(null, { status: 200 });
				}
				return respond(call);
			});

			return { fetchFn, seen };
		}

		it('GET retry after refresh uses a fresh Request without the stale cookie header', async () => {
			const { fetchFn, seen } = createSvelteKitLikeFetch(({ cookie }) =>
				cookie === FRESH
					? new Response(JSON.stringify({ id: 'u1' }), {
							status: 200,
							headers: { 'Content-Type': 'application/json' }
						})
					: challengeResponse()
			);

			const client = createApiClient(fetchFn, 'http://localhost', [
				createAuthMiddleware(fetchFn, 'http://localhost')
			]);
			const { response, data } = await client.GET('/api/users/me');

			expect(seen.map((c) => c.pathname)).toEqual([
				'/api/users/me',
				'/api/auth/refresh',
				'/api/users/me'
			]);
			const [first, , retry] = seen;
			expect(first?.cookie).toBe(STALE);
			expect(retry?.request).not.toBe(first?.request);
			expect(retry?.cookie).toBe(FRESH);
			expect(response.status).toBe(200);
			expect(data).toEqual({ id: 'u1' });
		});

		it('PATCH mutation is replayed after refresh with the fresh cookie and body', async () => {
			const bodies: string[] = [];
			const { fetchFn, seen } = createSvelteKitLikeFetch(async ({ request, cookie }) => {
				bodies.push(await request.text());
				return cookie === FRESH
					? new Response(JSON.stringify({ id: 'u1', firstName: 'Ada' }), {
							status: 200,
							headers: { 'Content-Type': 'application/json' }
						})
					: challengeResponse();
			});

			const client = createApiClient(fetchFn, 'http://localhost', [
				createAuthMiddleware(fetchFn, 'http://localhost')
			]);
			const { response } = await client.PATCH('/api/users/me', {
				body: { firstName: 'Ada' }
			});

			expect(response.status).toBe(200);
			expect(seen.map((c) => c.pathname)).toEqual([
				'/api/users/me',
				'/api/auth/refresh',
				'/api/users/me'
			]);
			expect(seen[2]?.request.method).toBe('PATCH');
			expect(seen[2]?.cookie).toBe(FRESH);
			expect(bodies).toEqual(['{"firstName":"Ada"}', '{"firstName":"Ada"}']);
		});

		it('refresh fails - onAuthFailure once, caller gets the original 401 with a readable body', async () => {
			const onAuthFailure = vi.fn();
			const fetchFn = vi.fn<typeof fetch>(async (input) => {
				const request = input instanceof Request ? input : new Request(String(input));
				return new URL(request.url).pathname === '/api/auth/refresh'
					? problemResponse(401, 'auth_token_missing')
					: challengeResponse();
			});

			const client = createApiClient(fetchFn, 'http://localhost', [
				createAuthMiddleware(fetchFn, 'http://localhost', onAuthFailure)
			]);
			const { response, error } = await client.PATCH('/api/users/me', {
				body: { firstName: 'Ada' }
			});

			expect(onAuthFailure).toHaveBeenCalledOnce();
			expect(fetchFn).toHaveBeenCalledTimes(2); // original + refresh, no replay
			expect(response.status).toBe(401);
			expect(error).toMatchObject({ code: 'auth_not_authenticated' });
		});

		it('a later middleware short-circuiting onRequest does not break subsequent calls', async () => {
			const fetchFn = vi.fn<typeof fetch>(async () => new Response(null, { status: 200 }));
			const shortCircuited = new Response(JSON.stringify({ id: 'cached' }), {
				status: 200,
				headers: { 'Content-Type': 'application/json' }
			});
			let shortCircuitNext = true;
			const cacheMiddleware: Middleware = {
				onRequest() {
					if (shortCircuitNext) {
						shortCircuitNext = false;
						return shortCircuited;
					}
					return undefined;
				}
			};

			// Auth middleware runs first, so it stores a clone that is never
			// claimed by onResponse/onError. The WeakMap keyed by the per-call
			// options object lets it be garbage-collected with the call.
			const client = createApiClient(fetchFn, 'http://localhost', [
				createAuthMiddleware(fetchFn, 'http://localhost'),
				cacheMiddleware
			]);

			const first = await client.GET('/api/users/me');
			expect(first.data).toEqual({ id: 'cached' });
			expect(fetchFn).not.toHaveBeenCalled();

			// The orphaned entry does not interfere with the next call's challenge handling.
			fetchFn.mockResolvedValueOnce(challengeResponse()); // original
			fetchFn.mockResolvedValueOnce(mockResponse(200)); // refresh
			fetchFn.mockResolvedValueOnce(
				new Response(JSON.stringify({ id: 'u1' }), {
					status: 200,
					headers: { 'Content-Type': 'application/json' }
				})
			); // replay
			const second = await client.GET('/api/users/me');
			expect(second.data).toEqual({ id: 'u1' });
			expect(fetchFn).toHaveBeenCalledTimes(3);
		});

		it('business 401 on login is not refreshed or replayed', async () => {
			const { fetchFn, seen } = createSvelteKitLikeFetch(() =>
				problemResponse(401, 'auth_login_invalid_credentials')
			);

			const client = createApiClient(fetchFn, 'http://localhost', [
				createAuthMiddleware(fetchFn, 'http://localhost')
			]);
			const { response, error } = await client.POST('/api/auth/login', {
				body: { username: 'a@b.c', password: 'wrong' }
			});

			expect(response.status).toBe(401);
			expect(error).toMatchObject({ code: 'auth_login_invalid_credentials' });
			expect(seen.map((c) => c.pathname)).toEqual(['/api/auth/login']);
		});
	});
});
