import { createApiClient } from '#lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config';
import { hasPermission } from '#lib/utils';
import * as m from '#lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.assistant.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const { data, response } = await createApiClient(fetch, url.origin).GET(
		'/api/v1/admin/assistant'
	);

	if (!response.ok) {
		throw error(response.status, m.serverError_failedToLoadAssistantSettings());
	}
	// An ok response without a body leaves nothing to render.
	if (!data) throw error(500, m.serverError_failedToLoadAssistantSettings());

	return { settings: data };
};
