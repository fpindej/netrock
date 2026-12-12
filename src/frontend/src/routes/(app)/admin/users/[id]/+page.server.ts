import { createApiClient, getErrorMessage } from '$lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '$lib/config';
import { hasPermission, Permissions } from '$lib/utils';
import * as m from '$lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, params, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.users.permission)) {
		throw redirect(303, routes.dashboard);
	}

	const client = createApiClient(fetch, url.origin);

	// The roles list needs roles.view; without it the API answers 403, so skip the request
	// and render the page without role assignment instead of showing a load failure.
	const canViewRoles = hasPermission(user, Permissions.Roles.View);

	const [userResult, rolesResult] = await Promise.all([
		client.GET('/api/v1/admin/users/{id}', {
			params: { path: { id: params.id } }
		}),
		canViewRoles ? client.GET('/api/v1/admin/roles') : null
	]);

	if (!userResult.response.ok) {
		throw error(
			userResult.response.status,
			getErrorMessage(userResult.error, m.serverError_failedToLoadUserDetails())
		);
	}

	const rolesLoadFailed = rolesResult !== null && !rolesResult.response.ok;
	if (rolesLoadFailed) {
		console.warn(
			`Failed to load roles list (HTTP ${rolesResult.response.status}) - ` +
				'user detail page will render without role assignment options'
		);
	}

	const rolesLoaded = rolesResult !== null && !rolesLoadFailed;

	return {
		adminUser: userResult.data,
		roles: rolesLoaded ? (rolesResult.data ?? []) : [],
		rolesLoaded,
		rolesLoadFailed
	};
};
