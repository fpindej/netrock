import { createApiClient, getErrorMessage } from '$lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '$lib/config';
import { hasPermission } from '$lib/utils';
import * as m from '$lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, params, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.roles.permission)) {
		throw redirect(303, routes.dashboard);
	}

	const client = createApiClient(fetch, url.origin);

	const [roleResult, permissionsResult, rolesResult] = await Promise.all([
		client.GET('/api/v1/admin/roles/{id}', { params: { path: { id: params.id } } }),
		client.GET('/api/v1/admin/permissions'),
		// Only for the built-in ranks in the rank help text, so a failure just leaves them out
		client.GET('/api/v1/admin/roles')
	]);

	if (!roleResult.response.ok) {
		throw error(
			roleResult.response.status,
			getErrorMessage(roleResult.error, m.serverError_failedToLoadRole())
		);
	}

	const permissionsLoadFailed = !permissionsResult.response.ok;
	if (permissionsLoadFailed) {
		console.warn(
			`Failed to load permissions list (HTTP ${permissionsResult.response.status}) - ` +
				'role detail page will render without permission editing'
		);
	}

	if (!rolesResult.response.ok) {
		console.warn(
			`Failed to load roles list (HTTP ${rolesResult.response.status}) - ` +
				'role detail page will render the rank help without the built-in ranks'
		);
	}

	return {
		role: roleResult.data,
		roles: rolesResult.response.ok ? (rolesResult.data ?? []) : [],
		permissionGroups: permissionsLoadFailed ? [] : (permissionsResult.data ?? []),
		permissionsLoadFailed
	};
};
