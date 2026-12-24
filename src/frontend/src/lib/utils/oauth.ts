import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import * as m from '#lib/paraglide/messages';

/**
 * Initiates an OAuth challenge by requesting an authorization URL from the
 * backend and redirecting the browser. Shows a toast on failure.
 *
 * Returns `true` when the browser is navigating to the provider (callers
 * should keep their loading state active). Returns `false` on failure.
 * All error reporting is handled internally - callers only need to check
 * the return value.
 */
export async function startOAuthChallenge(provider: string): Promise<boolean> {
	try {
		const redirectUri = `${window.location.origin}/oauth/callback`;
		const { response, data } = await browserClient.POST('/api/auth/external/challenge', {
			body: { provider, redirectUri }
		});

		if (response.ok && data?.authorizationUrl) {
			window.location.href = data.authorizationUrl;
			return true;
		}
	} catch {
		// Network error - fall through to toast
	}

	toast.error(m.oauth_challengeError());
	return false;
}

/**
 * Starts an OAuth challenge that links a provider to the signed-in user.
 *
 * The challenge endpoint is anonymous, so an expired access token would
 * silently start a sign-in instead of a link. Fetching the current user first
 * lets the auth middleware refresh the session, or fail before the challenge.
 *
 * Same return value and error reporting as {@link startOAuthChallenge}, except
 * that an expired session shows no toast here: the auth middleware already
 * reports it and redirects to login.
 */
export async function startOAuthLink(provider: string): Promise<boolean> {
	try {
		const { response } = await browserClient.GET('/api/users/me');
		if (response.ok) {
			return await startOAuthChallenge(provider);
		}
		if (response.status === 401) {
			return false;
		}
	} catch {
		// Network error - fall through to toast
	}

	toast.error(m.oauth_challengeError());
	return false;
}
