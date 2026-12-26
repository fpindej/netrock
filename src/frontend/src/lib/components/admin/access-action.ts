import { refreshAll } from '$app/navigation';
import { getErrorCode } from '#lib/api';
import { runAdminAction } from './admin-action';

// Several stale decisions come back as domain errors with HTTP 400.
const staleDecisions = new Set([
	'admin_user_not_found',
	'admin_hierarchy_insufficient',
	'admin_role_assign_above_rank',
	'admin_role_remove_above_rank',
	'admin_role_assign_escalation',
	'admin_role_assign_failed',
	'admin_role_remove_failed',
	'admin_role_not_found',
	'admin_role_already_assigned',
	'admin_role_not_assigned',
	'admin_two_factor_not_enabled',
	'roles_role_not_found',
	'roles_role_has_users',
	'roles_rank_insufficient',
	'roles_cannot_grant_unheld_permission',
	'roles_target_permissions_unheld',
	'roles_permissions_update_conflict'
]);

/** Refresh server decisions before the operator retries a rejected user or role change. */
export function runAccessAction(
	request: Parameters<typeof runAdminAction>[0],
	options: Parameters<typeof runAdminAction>[1]
) {
	return runAdminAction(async () => {
		const result = await request();
		const { status } = result.response;
		if (
			[403, 404, 409, 412].includes(status) ||
			staleDecisions.has(getErrorCode(result.error) ?? '')
		) {
			await refreshAll();
		}
		return result;
	}, options);
}
