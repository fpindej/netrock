/**
 * Client-side role editor, scope and audit trail utilities.
 * Ranks, scopes and every authority flag come from the admin API - the server is authoritative.
 */

import type { CreateRoleRequest, PermissionGroup, RoleScope, UpdateRoleRequest } from '$lib/types';

/** Why the user detail page cannot show the target's audit trail. */
export type AuditTrailRestriction = 'rank' | 'permission';

/**
 * Names the cause of a 403 from the user audit trail endpoint by its error `code`. Only
 * `admin_hierarchy_insufficient` means the target ranks at or above the caller; any other 403,
 * such as a session that no longer holds `users.view`, is a missing permission.
 */
export function getAuditTrailRestriction(errorCode: string | null): AuditTrailRestriction {
	return errorCode === 'admin_hierarchy_insufficient' ? 'rank' : 'permission';
}

/**
 * Whether a user audit trail response is a failed load: any non-2xx status except 403 and 404,
 * which have their own restricted and not-found states. A 500 or a rate-limited 429 says nothing
 * about the trail, so it must never be shown as an empty one.
 */
export function isAuditTrailLoadFailure(status: number): boolean {
	const ok = status >= 200 && status < 300;
	return !ok && status !== 403 && status !== 404;
}

/** Inputs for {@link getRoleEditorState}: the session gate plus the role detail response. */
export interface RoleEditorInput {
	/**
	 * Whether the session holds `roles.manage`. The server flags already require it; this is a
	 * defensive gate for a session that has gone stale against them.
	 */
	hasRolesManage: boolean;
	/**
	 * Server-authoritative: the caller holds `roles.manage`, ranks strictly above the role and
	 * holds every permission it grants.
	 */
	canManage: boolean;
	/**
	 * Server-authoritative: the caller holds `roles.manage` and either `canManage` is true or the
	 * caller holds the role themselves.
	 */
	canEditDescription: boolean;
	grantsAllPermissions: boolean;
	isSystem: boolean;
	userCount: number;
	/**
	 * Server-authoritative: the role detail's `rankRange` is set, so the server lets the caller
	 * change the role's position. It is null for a role the caller cannot manage and for a system
	 * role.
	 */
	positionChangeable: boolean;
}

/** Why the role details card is read-only, in whole or in part. */
export type RoleDetailsNotice = 'readOnly' | 'descriptionOnly' | 'cannotManage';

/** Why the role permissions card is read-only. */
export type RolePermissionsNotice =
	'readOnly' | 'permissionsFixed' | 'permissionsRank' | 'cannotManage';

/** What the role editor lets the caller change, and the notices explaining the rest. */
export interface RoleEditorState {
	canEditName: boolean;
	canEditDescription: boolean;
	/**
	 * Whether the role detail offers Move: the caller can manage the role, it is a custom role
	 * (a system role keeps a fixed level) and the server says its position can change. The
	 * server checks every place again.
	 */
	canMove: boolean;
	canEditPermissions: boolean;
	/**
	 * Whether the delete section shows: a custom role the caller can manage. Its button stays
	 * disabled unless {@link canDelete}, which the section's description explains.
	 */
	showsDelete: boolean;
	canDelete: boolean;
	/** Undefined exactly when the caller can manage the role. */
	detailsNotice: RoleDetailsNotice | undefined;
	/** Undefined exactly when the permissions are editable. */
	permissionsNotice: RolePermissionsNotice | undefined;
}

/** The caller's authority over a role: the server flags gated on the session's `roles.manage`. */
interface RoleEditorAuthority {
	hasRolesManage: boolean;
	canManage: boolean;
	canEditDescription: boolean;
}

/**
 * Derives what the role editor lets the caller change and which notice explains each read-only
 * card. Mirrors the server rule for UX only - the API is authoritative.
 */
export function getRoleEditorState(input: RoleEditorInput): RoleEditorState {
	const authority: RoleEditorAuthority = {
		hasRolesManage: input.hasRolesManage,
		canManage: input.hasRolesManage && input.canManage,
		canEditDescription: input.hasRolesManage && input.canEditDescription
	};

	return {
		canEditName: authority.canManage && !input.isSystem,
		canEditDescription: authority.canEditDescription,
		canMove: authority.canManage && !input.isSystem && input.positionChangeable,
		canEditPermissions: authority.canManage && !input.grantsAllPermissions,
		showsDelete: authority.canManage && !input.isSystem,
		canDelete: authority.canManage && !input.isSystem && input.userCount === 0,
		detailsNotice: getRoleDetailsNotice(authority),
		permissionsNotice: getRolePermissionsNotice(authority, input.grantsAllPermissions)
	};
}

/** Notice for the details card (name and description). */
function getRoleDetailsNotice({
	hasRolesManage,
	canManage,
	canEditDescription
}: RoleEditorAuthority): RoleDetailsNotice | undefined {
	if (!hasRolesManage) return 'readOnly';
	if (canManage) return undefined;
	return canEditDescription ? 'descriptionOnly' : 'cannotManage';
}

/** Notice for the permissions card, naming the actual cause of the read-only state. */
function getRolePermissionsNotice(
	{ hasRolesManage, canManage, canEditDescription }: RoleEditorAuthority,
	grantsAllPermissions: boolean
): RolePermissionsNotice | undefined {
	if (!hasRolesManage) return 'readOnly';
	// Fixed whatever the caller's authority, so it is checked before the authority branches: a
	// Superuser viewing the Superuser role holds it at its own rank, yet the cause is not rank.
	if (grantsAllPermissions) return 'permissionsFixed';
	if (canManage) return undefined;
	// Holding a role means holding every permission it grants, so a held role the caller cannot
	// manage is always at the caller's own rank: the rank notice is the accurate one.
	return canEditDescription ? 'permissionsRank' : 'cannotManage';
}

/** The values of the create role dialog, as typed. */
export interface CreateRoleFields {
	name: string;
	description: string;
}

/**
 * Builds the create role request: name and description trimmed (an empty description is sent as
 * `null`). It sends no rank, so every new role starts in No authority (rank 0) and is placed
 * afterwards with Move.
 */
export function buildCreateRoleBody({ name, description }: CreateRoleFields): CreateRoleRequest {
	return { name: name.trim(), description: description.trim() || null };
}

/** The values of the role details card, as typed, and whether the name may be changed. */
export interface UpdateRoleFields {
	name: string;
	description: string;
	canEditName: boolean;
}

/**
 * Builds the role update request. The name is sent only when it may be changed. It never carries a
 * rank, so the server keeps the role's position: a role moves only through Move
 * (`PUT /api/v1/admin/roles/{id}/position`), which places it relative to other roles.
 */
export function buildUpdateRoleBody({
	name,
	description,
	canEditName
}: UpdateRoleFields): UpdateRoleRequest {
	return { name: canEditName ? name : null, description };
}

/**
 * The permissions the role editor shows as checked. A grants-all role stores no permission
 * claims but holds every permission, so every listed permission shows checked. Display only:
 * the editor is read-only for such roles and never saves this set.
 */
export function getDisplayedRolePermissions(
	selected: string[],
	permissionGroups: PermissionGroup[],
	grantsAllPermissions: boolean
): string[] {
	return grantsAllPermissions
		? permissionGroups.flatMap((group) => group.permissions ?? [])
		: selected;
}

/**
 * Whether a role or permission group has platform scope: decides the "Platform" badge and which
 * permission groups a role can be granted. Only the exact `Platform` value counts; any other value,
 * including a missing one, reads as tenant scope, as on the server, so a role of unexpected scope is
 * never offered platform permissions.
 */
export function isPlatformScope(scope: RoleScope | undefined): boolean {
	return scope === 'Platform';
}

/**
 * The permission groups the role editor lists for a role. A tenant role can never be granted a
 * platform permission (the server answers `roles_platform_permission_not_assignable`), so the
 * platform groups are hidden for it; a platform role lists every group.
 */
export function getAssignablePermissionGroups(
	permissionGroups: PermissionGroup[],
	roleScope: RoleScope | undefined
): PermissionGroup[] {
	return isPlatformScope(roleScope)
		? permissionGroups
		: permissionGroups.filter((group) => !isPlatformScope(group.scope));
}

/**
 * The permissions to send when saving a role: for a tenant role, the selection without any
 * permission of a platform group, which the server would reject. It removes platform permissions
 * instead of keeping only the listed ones, so even a save without the permission list (no groups,
 * which the editor does not offer) could never empty the role.
 */
export function getRolePermissionsToSave(
	selected: string[],
	permissionGroups: PermissionGroup[],
	roleScope: RoleScope | undefined
): string[] {
	if (isPlatformScope(roleScope)) return selected;

	const platformPermissions = new Set(
		permissionGroups
			.filter((group) => isPlatformScope(group.scope))
			.flatMap((group) => group.permissions ?? [])
	);
	return selected.filter((permission) => !platformPermissions.has(permission));
}

// --- Role detail permissions (#603): hidden platform groups and held-permission locks ---

/**
 * The names of the permission groups the editor hides for a role: the platform groups, for a
 * tenant role. Empty for a platform role, which lists every group.
 */
export function getHiddenPlatformGroupNames(
	permissionGroups: PermissionGroup[],
	roleScope: RoleScope | undefined
): string[] {
	if (isPlatformScope(roleScope)) return [];
	return permissionGroups
		.filter((group) => isPlatformScope(group.scope))
		.map((group) => group.category ?? '')
		.filter((name) => name !== '');
}

/**
 * The permissions the editor lets the caller grant, or `null` when the permission list is not
 * editable, so no row of a read-only editor claims a reason the caller cannot act on.
 */
export function getGrantablePermissions(
	canEditPermissions: boolean,
	grantablePermissions: string[] | null | undefined
): ReadonlySet<string> | null {
	return canEditPermissions ? new Set(grantablePermissions ?? []) : null;
}
