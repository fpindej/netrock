import { createApiClient, getErrorMessage } from '#lib/api/index.ts';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config/index.ts';
import { hasPermission } from '#lib/utils/index.ts';
import * as m from '#lib/paraglide/messages.js';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, params, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.users.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const client = createApiClient(fetch, url.origin);

	// The role-assignment read model needs only users.view, like the user itself, and carries
	// every flag the page acts on, so the role and account actions follow the server's rules.
	const [userResult, assignmentResult] = await Promise.all([
		client.GET('/api/v1/admin/users/{id}', {
			params: { path: { id: params.id } }
		}),
		client.GET('/api/v1/admin/users/{id}/role-assignment', {
			params: { path: { id: params.id } }
		})
	]);

	if (!userResult.response.ok) {
		throw error(
			userResult.response.status,
			getErrorMessage(userResult.error, m.serverError_failedToLoadUserDetails())
		);
	}
	// An ok response without a body leaves nothing to render.
	if (!userResult.data) throw error(500, m.serverError_failedToLoadUserDetails());

	// A failed assignment request does not fail the page: it renders with role and account
	// actions locked, and `assignment` is null.
	const assignment = assignmentResult.response.ok ? (assignmentResult.data ?? null) : null;
	if (!assignment) {
		console.warn(
			`Failed to load the user role assignment (HTTP ${assignmentResult.response.status}) - ` +
				'user detail page will render with role and account actions locked'
		);
	}

	return {
		adminUser: userResult.data,
		assignment
	};
};
