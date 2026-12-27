import {
	API_URL,
	TURNSTILE_SITE_KEY,
	PUBLIC_TURNSTILE_SITE_KEY,
	ALLOWED_ORIGINS
} from '$app/env/private';

/** The proxy appends its own path and query. Never echo configuration values in configuration errors. */
function apiBase(value: string | undefined) {
	if (!value) return 'http://localhost:{INIT_API_PORT}';
	const url = URL.parse(value);
	if (
		!url ||
		!/^https?:\/\//i.test(value.trimStart()) ||
		url.username ||
		url.password ||
		value.includes('?') ||
		value.includes('#')
	) {
		throw new Error('API_URL must be an HTTP(S) base URL without credentials, query or fragment');
	}
	return url.href.replace(/\/+$/, '');
}

export const SERVER_CONFIG = {
	API_URL: apiBase(API_URL),
	/** Cloudflare Turnstile site key - read at runtime so a single image works across environments. */
	TURNSTILE_SITE_KEY: TURNSTILE_SITE_KEY || PUBLIC_TURNSTILE_SITE_KEY || '',
	/**
	 * Extra origins the /api proxy accepts for JSON requests (e.g. an ngrok URL in dev).
	 * SvelteKit's own CSRF check still rejects form, multipart, text/plain and bodiless requests
	 * from other origins before the proxy runs; serve extra hostnames via ORIGIN or
	 * PROTOCOL_HEADER/HOST_HEADER instead.
	 */
	ALLOWED_ORIGINS:
		ALLOWED_ORIGINS?.split(',')
			.map((o) => o.trim())
			.filter(Boolean) ?? []
};
