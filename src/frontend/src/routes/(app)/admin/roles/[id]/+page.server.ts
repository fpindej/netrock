import { createApiClient, getErrorMessage } from '#lib/api/index.ts';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config/index.ts';
import { hasPermission } from '#lib/utils/index.ts';
import * as m from '#lib/paraglide/messages.js';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, params, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.roles.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const client = createApiClient(fetch, url.origin);

	const [roleResult, permissionsResult, rolesResult, authorityResult] = await Promise.all([
		client.GET('/api/v1/admin/roles/{id}', { params: { path: { id: params.id } } }),
		client.GET('/api/v1/admin/permissions'),
		// The other roles, for the Position card's levels, its impact note and the Move dialog's
		// level names; a failure leaves those and Move out, and the card still names this role's
		// user count and API rank
		client.GET('/api/v1/admin/roles'),
		// The caller's level, to mark it in the Position card; without it the highest held role
		// marks it, as on the roles page
		client.GET('/api/v1/admin/roles/authority')
	]);

	if (!roleResult.response.ok) {
		throw error(
			roleResult.response.status,
			getErrorMessage(roleResult.error, m.serverError_failedToLoadRole())
		);
	}
	// An ok response without a body leaves nothing to render.
	if (!roleResult.data) throw error(500, m.serverError_failedToLoadRole());

	const permissionsLoadFailed = !permissionsResult.response.ok;
	if (permissionsLoadFailed) {
		console.warn(
			`Failed to load permissions list (HTTP ${permissionsResult.response.status}) - ` +
				'role detail page will render without permission editing'
		);
	}

	const rolesLoadFailed = !rolesResult.response.ok;
	if (rolesLoadFailed) {
		console.warn(
			`Failed to load roles list (HTTP ${rolesResult.response.status}) - ` +
				'role detail page will render without the other roles around this role'
		);
	}

	if (!authorityResult.response.ok) {
		console.warn(
			`Failed to load role authority (HTTP ${authorityResult.response.status}) - ` +
				'role detail page will render without the caller level'
		);
	}

	return {
		role: roleResult.data,
		roles: rolesLoadFailed ? [] : (rolesResult.data ?? []),
		rolesLoadFailed,
		authority: authorityResult.response.ok ? (authorityResult.data ?? null) : null,
		permissionGroups: permissionsLoadFailed ? [] : (permissionsResult.data ?? []),
		permissionsLoadFailed
	};
};
