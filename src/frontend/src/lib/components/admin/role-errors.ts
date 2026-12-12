import type { ErrorMessagesByCode } from '$lib/api';
import * as m from '$lib/paraglide/messages';

/**
 * Translations for the error codes the role mutations return: the role-authority codes of role
 * update, delete and set-permissions; the rank codes of role create and update
 * (`roles_rank_insufficient` also when the requested rank is at or above the caller's own,
 * `roles_rank_out_of_range` outside the tenant rank range, `roles_system_role_rank_cannot_be_changed`
 * for a system role, `roles_rank_requires_verified_holders` when a role is raised above 0 while a
 * user holding it has an unverified email); and two codes only set-permissions returns:
 * `roles_platform_permission_not_assignable`, when a tenant role is given a platform permission,
 * and `roles_permissions_update_conflict`, when the role's users kept changing while the
 * permissions were saved (nothing changed, so the save can be retried). Shared by every role
 * mutation so the messages stay consistent.
 */
export const roleAuthorityErrorMessages: ErrorMessagesByCode = {
	roles_rank_insufficient: m.admin_roles_rankInsufficient,
	roles_rank_out_of_range: m.admin_roles_rankOutOfRange,
	roles_system_role_rank_cannot_be_changed: m.admin_roles_systemRankReadonly,
	roles_rank_requires_verified_holders: m.admin_roles_rankRequiresVerifiedHolders,
	roles_target_permissions_unheld: m.admin_roles_targetPermissionsUnheld,
	roles_platform_permission_not_assignable: m.admin_roles_platformPermissionNotAssignable,
	roles_permissions_update_conflict: m.admin_roles_permissionsUpdateConflict
};
