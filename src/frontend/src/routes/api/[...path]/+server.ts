import type { RequestHandler } from './$types';
import type { paths } from '#lib/api/v1';
import { SERVER_CONFIG } from '#lib/config/server.ts';
import { isFetchErrorWithCode } from '#lib/api';

/**
 * Strips the `/api/` prefix from a generated API path to produce the proxy
 * route parameter.  The `satisfies` constraint ensures a compile error if
 * the path is renamed or removed from the OpenAPI spec.
 */
function proxyPath<P extends keyof paths>(path: P): string {
	return (path as string).replace(/^\/api\//, '');
}

/**
 * Auth endpoint paths that receive the `?useCookies=true` query parameter.
 * These are the only endpoints where the backend needs to set/read HttpOnly
 * cookies - all other endpoints rely on the cookie being forwarded
 * automatically by the browser.
 *
 * Derived from the generated `paths` type so route renames cause compile errors.
 */
const COOKIE_AUTH_PATHS = [
	proxyPath('/api/auth/login'),
	proxyPath('/api/auth/refresh'),
	proxyPath('/api/auth/two-factor/login'),
	proxyPath('/api/auth/two-factor/login/recovery'),
	proxyPath('/api/auth/external/challenge'),
	proxyPath('/api/auth/external/callback')
];

/** HTTP methods that can mutate state and are vulnerable to CSRF */
const UNSAFE_METHODS = ['POST', 'PUT', 'PATCH', 'DELETE'];

/**
 * Request headers forwarded to the backend.
 * Only headers the API needs are proxied - everything else is stripped
 * to avoid leaking browser metadata to internal services.
 */
const FORWARDED_REQUEST_HEADERS = [
	'accept',
	'accept-language',
	'authorization',
	'content-type',
	'content-length',
	'cookie',
	'if-match',
	'if-none-match',
	'if-modified-since'
];

/**
 * Response headers stripped before sending to the browser.
 * Prevents leaking internal infrastructure details and removes
 * hop-by-hop headers that are meaningless across the proxy boundary.
 */
const STRIPPED_RESPONSE_HEADERS = [
	'connection',
	'keep-alive',
	'transfer-encoding',
	'server',
	'x-powered-by'
];

/**
 * Validates that the request Origin header matches the app's own origin
 * or an explicitly configured allowed origin (ALLOWED_ORIGINS env var).
 * This prevents cross-site request forgery for cookie-authenticated requests
 * proxied through SvelteKit (SameSite=None cookies are sent cross-origin).
 *
 * Only enforced for state-changing methods - GET/HEAD/OPTIONS pass through.
 * Does not affect mobile or API-key clients since they call the backend directly.
 */
function isOriginAllowed(request: Request, url: URL): boolean {
	if (!UNSAFE_METHODS.includes(request.method)) {
		return true;
	}

	const origin = request.headers.get('origin');

	// Browsers always send Origin on cross-origin requests and on same-origin
	// POST/PUT/PATCH/DELETE. A missing Origin on an unsafe method means either
	// a same-origin request from an older browser or a non-browser client,
	// both are safe to allow through. SvelteKit's own CSRF check runs first and
	// rejects form, multipart, text/plain and bodiless unsafe requests whose
	// Origin is missing or differs from the served origin (ALLOWED_ORIGINS does
	// not relax it), so this function only decides requests with other content
	// types such as JSON.
	if (!origin) {
		return true;
	}

	if (origin === url.origin) {
		return true;
	}

	return SERVER_CONFIG.ALLOWED_ORIGINS.includes(origin);
}

/**
 * Build a filtered copy of request headers using the allowlist, then set the
 * forwarding headers from what this server determined itself. Client-sent
 * `X-Forwarded-*` and `Forwarded` headers are never passed through: the API
 * trusts the proxy's forwarding headers, so a passed-through value would let a
 * client choose the scheme or address the API sees.
 */
function filterRequestHeaders(source: Headers, clientAddress: string, url: URL): Headers {
	const filtered = new Headers();
	for (const name of FORWARDED_REQUEST_HEADERS) {
		const value = source.get(name);
		if (value) {
			filtered.set(name, value);
		}
	}

	// Pass the real client IP so the backend can partition rate limits per user.
	// SvelteKit resolves this from the connecting socket by default. When behind
	// a reverse proxy (nginx, Caddy), set ADDRESS_HEADER=x-forwarded-for (and
	// XFF_DEPTH to the number of trusted proxy hops if more than one) so
	// getClientAddress() reads the real IP from X-Forwarded-For.
	// See: https://svelte.dev/docs/kit/adapter-node#environment-variables-xff-depth
	filtered.set('x-forwarded-for', clientAddress);

	// The scheme of the request as SvelteKit sees it. adapter-node derives
	// url.protocol from ORIGIN, or from PROTOCOL_HEADER when that is set (only
	// behind a proxy that overwrites it), and defaults to https; the dev server
	// uses its own scheme.
	filtered.set('x-forwarded-proto', url.protocol.replace(/:$/, ''));

	return filtered;
}

/** Remove unwanted headers from the backend response. */
function stripResponseHeaders(response: Response): Response {
	const headers = new Headers(response.headers);
	for (const name of STRIPPED_RESPONSE_HEADERS) {
		headers.delete(name);
	}
	return new Response(response.body, {
		status: response.status,
		statusText: response.statusText,
		headers
	});
}

export const fallback: RequestHandler = async ({
	request,
	params,
	url,
	fetch,
	getClientAddress
}) => {
	if (!isOriginAllowed(request, url)) {
		return new Response(
			JSON.stringify({
				type: 'https://tools.ietf.org/html/rfc9110#section-15.5.4',
				title: 'Forbidden',
				status: 403,
				detail: 'Cross-origin requests are not allowed'
			}),
			{
				status: 403,
				headers: { 'Content-Type': 'application/problem+json' }
			}
		);
	}

	// SvelteKit gives us a decoded rest parameter. Keep segments as data and
	// use the same path for cookie selection and dispatch.
	const segments = params.path.split('/');
	if (
		/%2f|%5c/i.test(url.pathname) ||
		segments.some((part) => part === '.' || part === '..' || part.includes('\\'))
	) {
		return Response.json(
			{ title: 'Bad Request', status: 400, detail: 'Invalid API path' },
			{ status: 400, headers: { 'Content-Type': 'application/problem+json' } }
		);
	}
	const encodedPath = segments.map(encodeURIComponent).join('/');

	// Build target URL with query string
	const targetParams = new URLSearchParams(url.search);

	// ASP.NET Core matches routes and binds query keys case-insensitively.
	// Keep the browser on the cookie channel even with a duplicate query key.
	const authPath = params.path.toLowerCase().replace(/\/$/, '');
	if (COOKIE_AUTH_PATHS.includes(authPath)) {
		for (const name of new Set(targetParams.keys())) {
			if (name.toLowerCase() === 'usecookies') targetParams.delete(name);
		}
		targetParams.set('useCookies', 'true');
	}

	const queryString = targetParams.toString();
	const targetUrl = `${SERVER_CONFIG.API_URL}/api/${encodedPath}${queryString ? `?${queryString}` : ''}`;

	// Buffer the body instead of forwarding the incoming ReadableStream. undici
	// in Node 24.14 - 24.15 turned any 401 backend response into a network error
	// when the request body was a stream without a byte source ("expected
	// non-null body source"), which the proxy surfaced as a 502 instead of the
	// real 401 (nodejs/undici#5018). Buffering stays as the safe default on
	// newer runtimes.
	const body = request.body ? await request.arrayBuffer() : null;

	const newRequest = new Request(targetUrl, {
		method: request.method,
		redirect: 'error',
		signal: request.signal,
		headers: filterRequestHeaders(request.headers, getClientAddress(), url),
		body
	});

	try {
		const response = await fetch(newRequest);
		return stripResponseHeaders(response);
	} catch (err) {
		if (request.signal.aborted) return new Response(null, { status: 499 });
		// Network exceptions can include a URL or request data.
		const refused = isFetchErrorWithCode(err, 'ECONNREFUSED');
		console.error(refused ? 'Proxy connection refused' : 'Proxy request failed');

		if (refused) {
			return new Response(
				JSON.stringify({
					type: 'https://tools.ietf.org/html/rfc9110#section-15.6.4',
					title: 'Service Unavailable',
					status: 503,
					detail: 'Backend unavailable'
				}),
				{
					status: 503,
					headers: { 'Content-Type': 'application/problem+json' }
				}
			);
		}

		return new Response(
			JSON.stringify({
				type: 'https://tools.ietf.org/html/rfc9110#section-15.6.3',
				title: 'Bad Gateway',
				status: 502,
				detail: 'An unexpected error occurred while proxying the request'
			}),
			{
				status: 502,
				headers: { 'Content-Type': 'application/problem+json' }
			}
		);
	}
};
