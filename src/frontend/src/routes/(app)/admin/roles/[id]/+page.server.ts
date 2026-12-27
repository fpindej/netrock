import { createApiClient } from '#lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config';
import { hasPermission, isPlatformScoped } from '#lib/utils';
import * as m from '#lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, params, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.roles.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const client = createApiClient(fetch, url.origin);

	const [roleResult, permissionsResult, rolesResult, authorityResult] = await Promise.all([
		client.GET('/api/v1/admin/roles/{id}', { params: { path: { id: params.id } } }),
		client.GET('/api/v1/admin/permissions').catch(() => null),
		// The other roles, for the Position card's levels, its impact note and the Move dialog's
		// level names; a failure leaves those and Move out, and the card still names this role's
		// user count and API rank
		client.GET('/api/v1/admin/roles').catch(() => null),
		// The caller's level, to mark it in the Position card; without it the highest held role
		// marks it, as on the roles page
		client.GET('/api/v1/admin/roles/authority').catch(() => null)
	]);

	if (!roleResult.response.ok) {
		throw error(roleResult.response.status, m.serverError_failedToLoadRole());
	}
	// An ok response without a body leaves nothing to render.
	if (!roleResult.data) throw error(500, m.serverError_failedToLoadRole());

	if (!isPlatformScoped(roleResult.data)) throw error(404, m.serverError_failedToLoadRole());

	const permissionGroups = permissionsResult?.response.ok
		? (permissionsResult.data ?? []).filter(isPlatformScoped)
		: [];
	const permissionsLoadFailed = permissionGroups.length === 0;
	if (permissionsLoadFailed) {
		console.warn(
			`Failed to load permissions list (HTTP ${permissionsResult?.response.status ?? 'unavailable'}) - ` +
				'role detail page will render without permission editing'
		);
	}

	const roles = rolesResult?.response.ok ? (rolesResult.data ?? []).filter(isPlatformScoped) : [];
	const rolesLoadFailed = roles.length === 0;
	if (rolesLoadFailed) {
		console.warn(
			`Failed to load roles list (HTTP ${rolesResult?.response.status ?? 'unavailable'}) - ` +
				'role detail page will render without the other roles around this role'
		);
	}

	if (!authorityResult?.response.ok || !authorityResult.data) {
		console.warn(
			`Failed to load role authority (HTTP ${authorityResult?.response.status ?? 'unavailable'}) - ` +
				'role detail page will render without the caller level'
		);
	}

	return {
		role: roleResult.data,
		roles,
		rolesLoadFailed,
		authority: authorityResult?.response.ok ? (authorityResult.data ?? null) : null,
		permissionGroups,
		permissionsLoadFailed
	};
};
