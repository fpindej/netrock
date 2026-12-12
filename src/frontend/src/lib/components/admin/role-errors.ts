import type { ErrorMessagesByCode } from '$lib/api';
import * as m from '$lib/paraglide/messages';

/**
 * Translations for the role-authority error codes returned by role update, delete and
 * set-permissions. Shared by every role mutation so the messages stay consistent.
 */
export const roleAuthorityErrorMessages: ErrorMessagesByCode = {
	roles_rank_insufficient: m.admin_roles_rankInsufficient,
	roles_target_permissions_unheld: m.admin_roles_targetPermissionsUnheld
};
