import type { ErrorMessagesByCode } from '#lib/api';
import * as m from '#lib/paraglide/messages';

/**
 * Overrides of the default error messages for moving a role (`PUT /api/v1/admin/roles/{id}/position`),
 * where the code needs wording about the move: `roles_rank_insufficient` also covers the target place,
 * and `validation_failed` is a place the server no longer accepts, such as the role as its own anchor.
 */
export const rolePlacementErrorMessages: ErrorMessagesByCode = {
	roles_rank_insufficient: m.admin_roles_positionRankInsufficient,
	roles_role_not_found: m.admin_roles_positionRoleNotFound,
	validation_failed: m.admin_roles_positionInvalid
};
