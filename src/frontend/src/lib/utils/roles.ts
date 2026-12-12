/**
 * Client-side role hierarchy, editor and scope utilities.
 * Ranks and scopes come from the admin roles API (`role.rank`, `role.scope`) - the server is
 * authoritative.
 */

import type {
	AdminRole,
	CreateRoleRequest,
	PermissionGroup,
	RoleScope,
	UpdateRoleRequest
} from '$lib/types';

/**
 * Map of role name to hierarchy rank, built from the admin roles API. Keyed by name because user
 * payloads carry role names and a name identifies exactly one role: role names are globally
 * unique (the API rejects duplicates and reserved system names). Rank alone orders the roles and
 * is compared strictly, as the server does (see {@link canManageUser}), so no role id or scope is
 * needed here.
 */
export type RoleRankMap = ReadonlyMap<string, number>;

/** Builds a role name to rank map from the admin roles list. */
export function buildRoleRankMap(roles: AdminRole[]): RoleRankMap {
	const rankMap = new Map<string, number>();
	for (const role of roles) {
		if (role.name) {
			rankMap.set(role.name, role.rank ?? 0);
		}
	}
	return rankMap;
}

/** Returns the numeric rank for a role name. Unknown roles return 0. */
export function getRoleRank(role: string, rankMap: RoleRankMap): number {
	return rankMap.get(role) ?? 0;
}

/** Returns the highest rank from a list of role names. */
export function getHighestRank(roles: string[], rankMap: RoleRankMap): number {
	return Math.max(0, ...roles.map((role) => getRoleRank(role, rankMap)));
}

/** Returns true if the caller's roles outrank the target's roles (strictly greater). */
export function canManageUser(
	callerRoles: string[],
	targetRoles: string[],
	rankMap: RoleRankMap
): boolean {
	return getHighestRank(callerRoles, rankMap) > getHighestRank(targetRoles, rankMap);
}

/** Inputs for {@link canViewUserAuditTrail}. */
export interface AuditTrailAccessInput {
	callerId: string | undefined;
	targetId: string | undefined;
	callerRoles: string[];
	targetRoles: string[];
	rankMap: RoleRankMap;
	/**
	 * False when the roles list was not loaded (it failed, or the caller lacks `roles.view`), so
	 * ranks cannot be compared client-side.
	 */
	ranksKnown: boolean;
}

/**
 * Whether the user detail page should fetch the target's audit trail. Mirrors the server rule
 * (self, or strictly higher rank) for UX only - the API is authoritative and answers 403.
 * When ranks are unknown the fetch is attempted and a 403 drives the restricted state.
 */
export function canViewUserAuditTrail({
	callerId,
	targetId,
	callerRoles,
	targetRoles,
	rankMap,
	ranksKnown
}: AuditTrailAccessInput): boolean {
	if (callerId !== undefined && callerId === targetId) return true;
	if (!ranksKnown) return true;
	return canManageUser(callerRoles, targetRoles, rankMap);
}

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
	 * Whether the rank field is editable: the caller can manage the role and it is a custom role.
	 * A system role's rank is fixed by its definition.
	 */
	canEditRank: boolean;
	canEditPermissions: boolean;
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
		canEditRank: authority.canManage && !input.isSystem,
		canEditPermissions: authority.canManage && !input.grantsAllPermissions,
		canDelete: authority.canManage && !input.isSystem && input.userCount === 0,
		detailsNotice: getRoleDetailsNotice(authority),
		permissionsNotice: getRolePermissionsNotice(authority, input.grantsAllPermissions)
	};
}

/** Notice for the details card (name, description and rank). */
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

/** The largest value the API's 32-bit rank field accepts. */
const MAX_ROLE_RANK = 2_147_483_647;

/**
 * Parses the rank a user typed into a role rank field. Mirrors the server's input rule only: a
 * whole number of at least 0 that fits the API's 32-bit integer. The upper limits (below the
 * caller's own rank and below every platform role) are left to the server, which answers
 * `roles_rank_insufficient` or `roles_rank_out_of_range`.
 *
 * @returns The rank, or `undefined` when the value is empty or not such a number.
 */
export function parseRoleRank(value: number | string | null | undefined): number | undefined {
	if (value === null || value === undefined) return undefined;
	const text = String(value).trim();
	if (!/^\d+$/.test(text)) return undefined;
	const rank = Number(text);
	return rank <= MAX_ROLE_RANK ? rank : undefined;
}

/** A role request body, or `rankInvalid` when the typed rank fails {@link parseRoleRank}. */
export type RoleRequestBody<T> =
	{ body: T; rankInvalid?: never } | { body?: never; rankInvalid: true };

/** The values of the create role dialog, as typed. */
export interface CreateRoleFields {
	name: string;
	description: string;
	/** A number input's value, so `null` while the field is empty. */
	rank: number | string | null;
}

/**
 * Builds the create role request: name and description trimmed (an empty description is sent as
 * `null`) and the typed rank parsed by {@link parseRoleRank}.
 */
export function buildCreateRoleBody({
	name,
	description,
	rank
}: CreateRoleFields): RoleRequestBody<CreateRoleRequest> {
	const parsedRank = parseRoleRank(rank);
	if (parsedRank === undefined) return { rankInvalid: true };
	return { body: { name: name.trim(), description: description.trim() || null, rank: parsedRank } };
}

/** The values of the role details card, as typed, and which of them the caller may change. */
export interface UpdateRoleFields {
	name: string;
	description: string;
	/** A number input's value, so `null` while the field is empty. */
	rank: number | string | null;
	canEditName: boolean;
	canEditRank: boolean;
}

/**
 * Builds the role update request. The name is sent only when it may be changed, and the rank only
 * when {@link RoleEditorState.canEditRank} allows it: a rank change is never covered by the
 * description-only exemption for a held role, so sending one there (even the current rank, or an
 * empty field) would be refused or rejected. Only an editable rank is validated.
 */
export function buildUpdateRoleBody({
	name,
	description,
	rank,
	canEditName,
	canEditRank
}: UpdateRoleFields): RoleRequestBody<UpdateRoleRequest> {
	const parsedRank = canEditRank ? parseRoleRank(rank) : null;
	if (parsedRank === undefined) return { rankInvalid: true };
	return { body: { name: canEditName ? name : null, description, rank: parsedRank } };
}

/**
 * The built-in tenant roles with their ranks, lowest first (for example `User 100, Admin 200`),
 * for the rank help text, so it shows where a custom role would sit. Taken from the roles list,
 * so it follows the server's definitions. Platform roles are left out: a custom role can never
 * reach their rank.
 */
export function formatBuiltInTenantRoleRanks(roles: AdminRole[]): string {
	return roles
		.filter((role) => role.isSystem && role.name && !isPlatformScope(role.scope))
		.map((role) => ({ name: role.name ?? '', rank: role.rank ?? 0 }))
		.sort((a, b) => a.rank - b.rank)
		.map((role) => `${role.name} ${role.rank}`)
		.join(', ');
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
