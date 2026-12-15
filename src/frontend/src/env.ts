import { defineEnvVars } from '@sveltejs/kit/env';

/**
 * Server environment variables, read from the environment when the app starts (never inlined
 * at build time), so one image works across deployments. All are private (`$app/env/private`)
 * and optional: `#lib/config/server.ts` applies the defaults and validates `API_URL`.
 * Adapter settings such as ORIGIN, PROTOCOL_HEADER, HOST_HEADER and XFF_DEPTH are read by
 * adapter-node itself and are not declared here.
 */
export const variables = defineEnvVars({
	API_URL: {
		description: 'Backend base URL the server-side proxy forwards /api/* to.',
		schema: (input) => input
	},
	TURNSTILE_SITE_KEY: {
		description: 'Cloudflare Turnstile site key, sent to the browser by the (public) layout load.',
		schema: (input) => input
	},
	PUBLIC_TURNSTILE_SITE_KEY: {
		description: 'Legacy name for TURNSTILE_SITE_KEY, used only when that one is unset.',
		schema: (input) => input
	},
	ALLOWED_ORIGINS: {
		description:
			'Comma-separated extra origins the /api proxy accepts for JSON requests (e.g. ngrok in dev). Does not relax SvelteKit CSRF for form, multipart or bodiless requests.',
		schema: (input) => input
	}
});
