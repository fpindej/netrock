import type { Middleware } from 'openapi-fetch';
import type { paths } from '#lib/api/v1';
import { getErrorCode } from '#lib/api/error-handling.ts';

/** The pathname used for cookie-based token refresh, tied to the generated OpenAPI spec. */
const REFRESH_PATHNAME = '/api/auth/refresh' satisfies keyof paths;

/**
 * ProblemDetails `code` values that mean "the caller has no valid access token".
 *
 * - `auth_not_authenticated` - emitted by the backend's authorization challenge
 *   (`ProblemDetailsAuthorizationHandler`) before the endpoint runs. Logout
 *   returns it from the endpoint, without side effects beyond cleared cookies.
 *
 * Deny by default: only these 401s trigger a refresh and replay. Business 401s
 * (wrong password, wrong 2FA code, refresh token missing/expired, locked
 * account) carry other codes and pass through untouched, so attempts are never
 * double-counted. `auth_user_not_found` (the caller's account or 2FA challenge
 * user no longer exists) is deliberately NOT in this set and passes through
 * like the business 401s: the endpoint has already run, the anonymous 2FA login
 * emits it too, and a refresh cannot succeed for a deleted user anyway.
 *
 * The wire string is pinned by the backend `ErrorMessagesTests` contract test;
 * adding a new backend 401 code that means "re-authenticate" requires updating
 * this set.
 */
const AUTH_CHALLENGE_CODES: ReadonlySet<string> = new Set(['auth_not_authenticated']);

/**
 * Returns `true` when a 401 response is the authentication challenge (missing,
 * expired or invalid access token) rather than a business-level 401.
 * Reads a clone so the original body stays available to the caller.
 *
 * `HEAD` responses never carry a body, so a 401 on a `HEAD` request cannot
 * expose its code and is treated as the challenge.
 */
async function isAuthChallenge(request: Request, response: Response): Promise<boolean> {
	if (request.method.toUpperCase() === 'HEAD') {
		return true;
	}
	try {
		const code = getErrorCode(await response.clone().json());
		return code !== null && AUTH_CHALLENGE_CODES.has(code);
	} catch {
		// Empty or non-JSON body - not a recognizable challenge.
		return false;
	}
}

/** Releases the unread body of a pristine clone that will not be replayed. */
function discard(pristine: Request): void {
	void pristine.body?.cancel().catch(() => undefined);
}

/**
 * Creates an openapi-fetch middleware that handles authentication-challenge
 * 401 responses by refreshing the access token via cookies and replaying the
 * original request once.
 *
 * Works on both browser-side and server-side (SvelteKit load functions).
 * On the browser, `onAuthFailure` typically calls `goto`/`refreshAll`.
 * On the server, omit `onAuthFailure` - a failed refresh simply passes
 * through the original 401 for the caller to handle.
 *
 * - `onRequest`: stores a pristine clone of every outgoing request before it
 *   is sent. The clone owns its own copy of the body, so JSON and multipart
 *   (FormData) bodies can be replayed.
 * - Memory: cloning tees the body, so a request body is buffered until the
 *   response arrives; the clone's branch is cancelled as soon as it is known
 *   not to be needed.
 * - On 401: only when the ProblemDetails `code` is an authentication challenge
 *   (see `AUTH_CHALLENGE_CODES`; any 401 on `HEAD`) does it trigger a single
 *   `POST /api/auth/refresh` (deduplicated across concurrent requests via a
 *   shared promise). Other 401s and 401s from the refresh endpoint itself pass
 *   through unchanged.
 * - If refresh succeeds: replays the pristine clone for **every** HTTP method.
 *   This is safe because the challenge 401 is produced before the endpoint
 *   changes anything, so the original request had no side effects. The replay goes
 *   straight to `fetch` (bypassing middleware), so it happens at most once
 *   per request - a second 401 is returned to the caller as-is.
 * - The replay never reuses the `Request` object that was already sent:
 *   SvelteKit's server-side `fetch` mutates it in place by writing a `cookie`
 *   header with the (now stale) access token, and an explicit `cookie` header
 *   overrides the cookies set by the refresh response. The pristine clone has
 *   no `cookie` header, so SvelteKit recomputes it from the updated cookie store.
 * - If refresh fails: invokes the `onAuthFailure` callback (e.g. to redirect
 *   to login) and returns the original 401.
 *
 * CSRF on the refresh POST is mitigated by the SvelteKit proxy's origin
 * check (`isOriginAllowed` in `+server.ts`) and `SameSite` cookie attributes.
 */
export function createAuthMiddleware(
	fetchFn: typeof fetch,
	baseUrl: string,
	onAuthFailure?: () => void | Promise<void>
): Middleware {
	const refreshUrl = `${baseUrl.replace(/\/$/, '')}${REFRESH_PATHNAME}`;
	let refreshPromise: Promise<Response> | null = null;

	// Pristine, never-sent copies of in-flight requests. Keyed by the per-call
	// `options` object: openapi-fetch (0.17) creates and freezes it once per
	// request and passes the same object to onRequest/onResponse/onError. A
	// WeakMap means an entry can never leak, even if another middleware
	// short-circuits so onResponse/onError never run. Entries are still
	// deleted explicitly as soon as the response (or error) arrives.
	const pristineRequests = new WeakMap<object, Request>();

	// Guards `onAuthFailure` against concurrent invocations within a single
	// refresh cycle. Reset to `false` each time a new refresh begins.
	// Safety invariant: the check-and-set on this flag is synchronous (no
	// `await` between reading and writing), so JavaScript's single-threaded
	// execution guarantees atomicity.
	let failureHandled = false;

	async function handleAuthFailure(): Promise<void> {
		if (failureHandled) {
			return;
		}
		failureHandled = true;
		try {
			await onAuthFailure?.();
		} catch {
			// Callback errors must not break the middleware - the caller
			// still needs the original 401 response for error handling.
		}
	}

	return {
		onRequest({ request, options }) {
			pristineRequests.set(options, request.clone());
			return undefined;
		},

		onError({ options }) {
			const pristine = pristineRequests.get(options);
			pristineRequests.delete(options);
			if (pristine) {
				discard(pristine);
			}
			return undefined;
		},

		async onResponse({ request, response, options }) {
			// Always take ownership of the pristine copy so nothing leaks,
			// regardless of which branch returns below.
			const pristine = pristineRequests.get(options);
			pristineRequests.delete(options);
			if (!pristine) {
				return undefined;
			}

			// Exact pathname match prevents false positives from URLs that
			// merely contain the substring (e.g. `/api/auth/refresh-tokens`).
			if (
				response.status !== 401 ||
				new URL(request.url).pathname === REFRESH_PATHNAME ||
				!(await isAuthChallenge(request, response))
			) {
				discard(pristine);
				return undefined;
			}

			// Deduplicate concurrent refresh calls into a single request.
			if (!refreshPromise) {
				failureHandled = false;
				refreshPromise = fetchFn(refreshUrl, {
					method: 'POST',
					credentials: 'same-origin'
				}).finally(() => {
					refreshPromise = null;
				});
			}

			let refreshed: boolean;
			try {
				refreshed = (await refreshPromise).ok;
			} catch {
				refreshed = false;
			}

			if (!refreshed) {
				discard(pristine);
				await handleAuthFailure();
				return undefined;
			}

			// Defensive: make sure no explicit cookie header survives into the
			// replay so SvelteKit's server fetch rebuilds it from the cookie
			// store (which now holds the refreshed tokens). Browsers treat
			// `cookie` as a forbidden header, so this is a no-op there.
			pristine.headers.delete('cookie');

			return fetchFn(pristine);
		}
	};
}
