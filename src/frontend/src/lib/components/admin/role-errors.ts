import type { ErrorMessagesByCode } from '#lib/api/index.ts';
import * as m from '#lib/paraglide/messages.js';

/**
 * Translations for the error codes the role mutations return: the role-authority codes of role
 * update, delete and set-permissions (`roles_rank_insufficient` for a role on the caller's level or
 * above, `roles_target_permissions_unheld` for a role granting a permission the caller does not
 * hold); and two codes only set-permissions returns: `roles_platform_permission_not_assignable`,
 * when a tenant role is given a platform permission, and `roles_permissions_update_conflict`, when
 * the role's users kept changing while the permissions were saved (nothing changed, so the save can
 * be retried). The other rank codes are left out: create and update never send a rank, so only a
 * move can return them (see {@link rolePlacementErrorMessages}). Shared by every role mutation so
 * the messages stay consistent.
 */
export const roleAuthorityErrorMessages: ErrorMessagesByCode = {
	roles_rank_insufficient: m.admin_roles_rankInsufficient,
	roles_target_permissions_unheld: m.admin_roles_targetPermissionsUnheld,
	roles_platform_permission_not_assignable: m.admin_roles_platformPermissionNotAssignable,
	roles_permissions_update_conflict: m.admin_roles_permissionsUpdateConflict
};

/**
 * Translations for the error codes of moving a role (`PUT /api/v1/admin/roles/{id}/position`):
 * the role-authority codes above, the rank codes worded as levels (the Move dialog shows no rank
 * number: `roles_rank_insufficient`, `roles_rank_out_of_range`,
 * `roles_system_role_rank_cannot_be_changed`, `roles_rank_requires_verified_holders`), `roles_position_no_room`,
 * `roles_position_anchor_not_found`, `roles_position_conflict` (the roles changed meanwhile;
 * nothing changed, so the places are loaded again), `roles_role_not_found` and
 * `validation_failed` (a place the server no longer accepts, such as the role as its own anchor).
 */
export const rolePlacementErrorMessages: ErrorMessagesByCode = {
	...roleAuthorityErrorMessages,
	roles_rank_insufficient: m.admin_roles_positionRankInsufficient,
	roles_rank_out_of_range: m.admin_roles_positionOutOfRange,
	roles_system_role_rank_cannot_be_changed: m.admin_roles_positionSystemRoleFixed,
	roles_rank_requires_verified_holders: m.admin_roles_positionRequiresVerifiedHolders,
	roles_position_no_room: m.admin_roles_positionNoRoom,
	roles_position_anchor_not_found: m.admin_roles_positionAnchorNotFound,
	roles_position_conflict: m.admin_roles_positionConflict,
	roles_role_not_found: m.admin_roles_positionRoleNotFound,
	validation_failed: m.admin_roles_positionInvalid
};
