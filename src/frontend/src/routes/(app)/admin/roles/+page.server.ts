import { createApiClient, getErrorMessage } from '#lib/api/index.ts';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config/index.ts';
import { hasPermission } from '#lib/utils/index.ts';
import * as m from '#lib/paraglide/messages.js';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.roles.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const client = createApiClient(fetch, url.origin);

	// Both endpoints need roles.view, which the page guard above already requires.
	const [rolesResult, authorityResult] = await Promise.all([
		client.GET('/api/v1/admin/roles'),
		client.GET('/api/v1/admin/roles/authority')
	]);

	if (!rolesResult.response.ok) {
		throw error(
			rolesResult.response.status,
			getErrorMessage(rolesResult.error, m.serverError_failedToLoadRoles())
		);
	}
	// An ok response without a body leaves nothing to render.
	if (!rolesResult.data) throw error(500, m.serverError_failedToLoadRoles());

	// The caller's authority is secondary: without it the ladder still renders from the per-role
	// server flags, just without the banner and the "You are here" marker.
	const authorityLoadFailed = !authorityResult.response.ok;
	if (authorityLoadFailed) {
		console.warn(
			`Failed to load the caller's role authority (HTTP ${authorityResult.response.status}) - ` +
				'roles page will render without the authority banner and marker'
		);
	}

	return {
		roles: rolesResult.data,
		authority: authorityLoadFailed ? null : (authorityResult.data ?? null),
		authorityLoadFailed
	};
};
