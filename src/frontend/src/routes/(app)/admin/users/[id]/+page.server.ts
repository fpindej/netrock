import { createApiClient, getErrorCode } from '#lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config';
import type { OperatorRecovery } from '#lib/types';
import { hasPermission, Permissions } from '#lib/utils';
import * as m from '#lib/paraglide/messages';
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
		client
			.GET('/api/v1/admin/users/{id}/role-assignment', {
				params: { path: { id: params.id } }
			})
			.catch(() => null)
	]);

	if (!userResult.response.ok) {
		throw error(userResult.response.status, m.serverError_failedToLoadUserDetails());
	}
	// An ok response without a body leaves nothing to render.
	if (!userResult.data) throw error(500, m.serverError_failedToLoadUserDetails());

	// A failed assignment request does not fail the page: it renders with role and account
	// actions locked, and `assignment` is null.
	const assignment = assignmentResult?.response.ok ? (assignmentResult.data ?? null) : null;
	if (!assignment) {
		console.warn(
			`Failed to load the user role assignment (HTTP ${assignmentResult?.response.status ?? 'unavailable'}) - ` +
				'user detail page will render with role and account actions locked'
		);
	}

	const target = userResult.data;
	let recovery: OperatorRecovery | undefined;
	if (
		assignment &&
		target.isLockedOut &&
		user.id !== target.id &&
		hasPermission(user, Permissions.PlatformOperators.Recover)
	) {
		// Never serialize the other operators' incidents into the page.
		const locks = await client.GET('/api/v1/admin/platform-operators/locks').catch(() => null);
		if (locks?.response.ok && locks.data) {
			recovery = locks.data.find((entry) => entry.userId === target.id);
		} else if (getErrorCode(locks?.error) === 'operator_recovery_reauthentication_required') {
			if (!assignment.canManage) recovery = 'signIn';
		} else if (locks?.response.status !== 403 && !assignment.canManage) {
			recovery = 'unavailable';
		}
	}

	return { adminUser: target, assignment, recovery };
};
