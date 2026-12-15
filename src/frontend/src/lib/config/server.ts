import {
	API_URL,
	TURNSTILE_SITE_KEY,
	PUBLIC_TURNSTILE_SITE_KEY,
	ALLOWED_ORIGINS
} from '$app/env/private';

export const SERVER_CONFIG = {
	API_URL: API_URL || 'http://localhost:{INIT_API_PORT}',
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

/** Validate API_URL is a well-formed URL at startup (only when explicitly set). */
if (API_URL) {
	try {
		new URL(SERVER_CONFIG.API_URL);
	} catch {
		throw new Error(`Invalid API_URL: "${SERVER_CONFIG.API_URL}" is not a valid URL`);
	}
}
