import { createApiClient } from '#lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config';
import { hasPermission } from '#lib/utils';
import * as m from '#lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.oauthProviders.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const client = createApiClient(fetch, url.origin);

	const { data, response } = await client.GET('/api/v1/admin/oauth-providers');

	if (!response.ok) {
		throw error(response.status, m.serverError_failedToLoadOAuthProviders());
	}
	// An ok response without a body leaves nothing to render.
	if (!data) throw error(500, m.serverError_failedToLoadOAuthProviders());

	return {
		// Only serialize fields the card uses, even if the API adds credential fields.
		providers: data.map(
			({ provider, displayName, isEnabled, clientId, hasClientSecret, source, version }) => ({
				provider,
				displayName,
				isEnabled,
				clientId,
				hasClientSecret,
				source,
				version
			})
		)
	};
};
