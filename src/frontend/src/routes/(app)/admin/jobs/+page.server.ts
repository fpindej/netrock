import { createApiClient, getErrorMessage } from '#lib/api/index.ts';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config/index.ts';
import { hasPermission } from '#lib/utils/index.ts';
import * as m from '#lib/paraglide/messages.js';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.jobs.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const client = createApiClient(fetch, url.origin);

	const { data, response, error: apiError } = await client.GET('/api/v1/admin/jobs');

	if (!response.ok) {
		throw error(response.status, getErrorMessage(apiError, m.serverError_failedToLoadJobs()));
	}
	// An ok response without a body leaves nothing to render.
	if (!data) throw error(500, m.serverError_failedToLoadJobs());

	return {
		jobs: data
	};
};
