import { browserClient, handleMutationError } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import * as m from '#lib/paraglide/messages';

/**
 * Counts the users who can sign in only through the provider, fresh from the server. Returns `null`
 * when the count is unknown; the error is then already shown and the provider must not be disabled.
 */
export async function loadDependentUserCount(
	provider: string,
	cooldown: { start(seconds: number): void }
): Promise<number | null> {
	const showError = () => toast.error(m.admin_oauthProviders_dependentUsersError());
	try {
		const { response, data, error } = await browserClient.GET(
			'/api/v1/admin/oauth-providers/{provider}/dependent-users',
			{ params: { path: { provider } }, cache: 'no-store' }
		);
		if (response.ok && data && Number.isSafeInteger(data.count) && data.count >= 0) {
			return data.count;
		}
		handleMutationError(response, error, {
			cooldown,
			fallback: m.admin_oauthProviders_dependentUsersError(),
			onError: showError
		});
	} catch {
		showError();
	}
	return null;
}
