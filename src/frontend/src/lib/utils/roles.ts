/**
 * Client-side role editor, scope and audit trail utilities.
 * Ranks, scopes and every authority flag come from the admin API - the server is authoritative.
 */

import type { CreateRoleRequest, PermissionGroup, RoleScope, UpdateRoleRequest } from '#lib/types';

/** Why the user detail page cannot show the target's audit trail. */
export type AuditTrailRestriction = 'rank' | 'permission';

/**
 * Names the cause of a 403 from the user audit trail endpoint by its error `code`. Only
 * `admin_hierarchy_insufficient` means the target ranks at or above the caller; any other 403,
 * such as a session that no longer holds `platform.users.view`, is a missing permission.
 */
export function getAuditTrailRestriction(errorCode: string | null): AuditTrailRestriction {
	return errorCode === 'admin_hierarchy_insufficient' ? 'rank' : 'permission';
}

/** Inputs for {@link getRoleEditorState}: the session gate plus the role detail response. */
export interface RoleEditorInput {
	/**
	 * Whether the session holds `platform.roles.manage`. The server flags already require it; this is a
	 * defensive gate for a session that has gone stale against them.
	 */
	hasRolesManage: boolean;
	/**
	 * Server-authoritative: the caller holds `platform.roles.manage`, ranks strictly above the role and
	 * holds every permission it grants.
	 */
	canManage: boolean;
	/**
	 * Server-authoritative: the caller holds `platform.roles.manage` and either `canManage` is true or the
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

/** The caller's authority over a role: the server flags gated on the session's `platform.roles.manage`. */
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
	return grantsAllPermissions ? permissionGroups.flatMap((group) => group.permissions) : selected;
}

/** Account administration accepts only explicitly platform-scoped roles and permissions. */
export function isPlatformScope(scope: RoleScope): boolean {
	return scope === 'Platform';
}

export function isPlatformScoped(item: { scope: RoleScope }): boolean {
	return isPlatformScope(item.scope);
}

/** Only platform groups can supply grants for a platform role. */
export function getAssignablePermissionGroups(
	permissionGroups: PermissionGroup[],
	roleScope: RoleScope
): PermissionGroup[] {
	return isPlatformScope(roleScope) ? permissionGroups.filter(isPlatformScoped) : [];
}

/** Limit both the saved selection and the expected grants to the platform catalog. */
export function getRolePermissionsToSave(
	selected: string[],
	permissionGroups: PermissionGroup[],
	roleScope: RoleScope
): string[] {
	const groups = getAssignablePermissionGroups(permissionGroups, roleScope);
	const permissions = new Set(groups.flatMap((group) => group.permissions));
	return selected.filter((permission) => permissions.has(permission));
}

/**
 * The permissions the editor lets the caller grant, or `null` when the permission list is not
 * editable, so no row of a read-only editor claims a reason the caller cannot act on.
 */
export function getGrantablePermissions(
	canEditPermissions: boolean,
	grantablePermissions: string[]
): ReadonlySet<string> | null {
	return canEditPermissions ? new Set(grantablePermissions) : null;
}
