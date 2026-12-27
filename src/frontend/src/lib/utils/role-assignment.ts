/**
 * User detail role assignment: the rank relation banner copy, the assign list grouping and the
 * lock reason labels, all worded by role and level, never by rank number. Every flag comes from
 * the server's role-assignment read model (`GET /api/v1/admin/users/{id}/role-assignment`);
 * nothing here decides what the caller may do.
 */

import * as m from '#lib/paraglide/messages';
import type {
	AssignableRole,
	AssignedRole,
	RoleAssignmentLockReason,
	UserHierarchyRelation,
	UserRoleAssignment
} from '#lib/types';
import { formatMissingPermissions } from './role-ladder';
import { formatRoleNamesAnd } from './role-placement';
import { isPlatformScoped } from './roles';

/** How the rank relation banner looks: the success banner or the dashed locked notice. */
export type RankRelationTone = 'outranks' | 'locked';

/** What the rank relation banner shows. */
export interface RankRelationCopy {
	tone: RankRelationTone;
	title: string;
	/** The line under the title, or `undefined` when there is nothing more to say. */
	body: string | undefined;
	/**
	 * The caller outranks the user but the server grants no role or account action, so a notice
	 * explains that the missing permissions, not the rank, are what lock the page.
	 */
	noPermissions: boolean;
}

/**
 * Whether the caller outranks the user. Only `CallerOutranks` counts: the relation is an open
 * set, so a value this client does not know reads as the caller not outranking the user.
 */
export function isCallerOutranking(relation: UserHierarchyRelation): boolean {
	return relation === 'CallerOutranks';
}

/** Whether the server grants the caller any role or account action on the user. */
function hasAnyAction(assignment: UserRoleAssignment): boolean {
	return !!(assignment.canAssignRoles || assignment.canManage || assignment.canManageTwoFactor);
}

/**
 * Whether the role list needs one visible note that changing roles takes `platform.users.assign_roles`:
 * the caller outranks the user and may act on the account but not on its roles, so each role
 * shows Locked under a success banner. With no action at all, the banner's notice says it.
 */
export function needsAssignRolesNote(assignment: UserRoleAssignment): boolean {
	return (
		isCallerOutranking(assignment.relation) &&
		!assignment.canAssignRoles &&
		hasAnyAction(assignment)
	);
}

/** `yes` when a list of highest roles holds several tied names, for the message variants. */
function tie(names: string[]): 'yes' | 'no' {
	return names.length > 1 ? 'yes' : 'no';
}

/**
 * The banner copy for the rank relation between the caller and the user, worded by role and
 * level, never by rank number. Both sides are named from the read model's `callerHighestRoles`
 * and `targetHighestRoles`; an empty side falls back to wording that names no role.
 */
export function getRankRelationCopy(assignment: UserRoleAssignment): RankRelationCopy {
	// Highest-role references have no scope. The assignment list can identify historical
	// references, but it may omit caller roles when the caller cannot assign roles.
	const excluded = new Set(
		[...assignment.currentRoles, ...assignment.assignableRoles]
			.filter((role) => !isPlatformScoped(role))
			.map((role) => role.id)
	);
	const names = (roles: UserRoleAssignment['targetHighestRoles']) =>
		roles.filter((role) => !excluded.has(role.id)).map((role) => role.name);
	const target = names(assignment.targetHighestRoles);
	const caller = names(assignment.callerHighestRoles);

	if (isCallerOutranking(assignment.relation)) {
		return {
			tone: 'outranks',
			title: m.admin_userDetail_outrankTitle(),
			body: getOutrankBody(caller, target),
			noPermissions: !hasAnyAction(assignment)
		};
	}

	return {
		tone: 'locked',
		// The caller's own account is not "this user": its title says what is locked instead.
		title:
			assignment.relation === 'Self'
				? m.admin_userDetail_reasonSelf()
				: m.admin_userDetail_lockedTitle(),
		body: getLockedBody(assignment.relation, caller, target),
		noPermissions: false
	};
}

/**
 * The success banner body: the caller's highest roles above the user's. A user without roles has
 * a role-free line; with no caller roles named the title says it all, so there is no body (an
 * outranking caller always holds a role, so this only guards a read model that omits them).
 */
function getOutrankBody(caller: string[], target: string[]): string | undefined {
	if (target.length === 0) return m.admin_userDetail_outrankBodyNoRoles();
	if (caller.length === 0) return undefined;
	return m.admin_userDetail_outrankBody({
		callerRoles: formatRoleNamesAnd(caller),
		targetRoles: formatRoleNamesAnd(target),
		callerTie: tie(caller),
		targetTie: tie(target)
	});
}

/** The locked notice body for a relation; `undefined` for a relation this client does not know. */
function getLockedBody(
	relation: UserHierarchyRelation,
	caller: string[],
	target: string[]
): string | undefined {
	const targetRoles = formatRoleNamesAnd(target);
	const targetTie = tie(target);
	switch (relation) {
		case 'Self':
			return m.admin_userDetail_lockedSelf();
		case 'SameRank':
			return target.length > 0
				? m.admin_userDetail_lockedSameRank({ targetRoles, targetTie })
				: m.admin_userDetail_lockedSameRankNoRoles();
		case 'TargetOutranks':
			// Without both sides named, say only that the user is above (a fail-closed scope
			// reports no caller roles).
			if (target.length === 0 || caller.length === 0) {
				return m.admin_userDetail_lockedOutranksNoRoles();
			}
			return m.admin_userDetail_lockedOutranks({
				callerRoles: formatRoleNamesAnd(caller),
				targetRoles,
				callerTie: tie(caller),
				targetTie
			});
		default:
			return undefined;
	}
}

/**
 * The explanation of each lock reason. Typed against the generated enum so that a value the API
 * adds fails `pnpm run check` until it is explained here.
 */
const LOCK_REASON_LABELS: Record<RoleAssignmentLockReason, (missing: string[]) => string> = {
	AssignRolesNotHeld: () => m.admin_userDetail_reasonAssignRolesNotHeld(),
	SelfAssignment: () => m.admin_userDetail_reasonSelf(),
	TargetNotOutranked: () => m.admin_userDetail_reasonTargetNotOutranked(),
	RankAboveCaller: () => m.admin_roles_reasonRankAbove(),
	RankEqualsCaller: () => m.admin_roles_reasonRankEqual(),
	// An empty list with this reason means the caller lacks platform.roles.view or the role grants all.
	PermissionsNotHeld: (missing) =>
		missing.length > 0
			? m.admin_roles_reasonPermissionsNotHeld({ permissions: formatMissingPermissions(missing) })
			: m.admin_roles_reasonPermissionsNotHeldGeneric(),
	EmailNotVerified: () => m.admin_userDetail_needsVerifiedEmail()
};

/** The text of a lock reason, or `undefined` for a missing or unknown reason. */
function getLockReasonText(
	reason: RoleAssignmentLockReason | null | undefined,
	missing: string[]
): string | undefined {
	return reason && Object.hasOwn(LOCK_REASON_LABELS, reason)
		? LOCK_REASON_LABELS[reason](missing)
		: undefined;
}

/**
 * Lock reasons that hold for the whole account rather than one role. The banner (or the
 * assign-roles note) states them once, so a current-role row shows only its Locked pill.
 */
const ACCOUNT_LOCK_REASONS: ReadonlySet<RoleAssignmentLockReason> = new Set([
	'AssignRolesNotHeld',
	'SelfAssignment',
	'TargetNotOutranked'
]);

/**
 * Why the caller cannot remove a role the user holds, when the reason is specific to that role;
 * `undefined` for an account-level reason stated once above the list, and for a missing or
 * unknown reason, since the row's "Locked" already says all that is known.
 */
export function getCurrentRoleLockText(role: AssignedRole): string | undefined {
	if (role.lockReason && ACCOUNT_LOCK_REASONS.has(role.lockReason)) return undefined;
	return getLockReasonText(role.lockReason, []);
}

/**
 * The second line of an assign list option: "Can assign", or why the role cannot be assigned,
 * with plain "Locked" for a missing or unknown reason (the lock reasons are an open set).
 */
export function getAssignableRoleText(role: AssignableRole): string {
	if (role.canAssign) return m.admin_userDetail_canAssign();
	return getLockReasonText(role.lockReason, role.missingPermissions) ?? m.admin_roles_locked();
}

/** The assign list split at the caller's level, each part in the server's order. */
export interface AssignableRoleGroups {
	/** Roles at or above the caller's level, listed above the "Your level" divider. */
	atOrAbove: AssignableRole[];
	/** Roles below the caller's level, listed under the divider. */
	below: AssignableRole[];
}

/**
 * Splits the assign list at the caller's rank for the "Your level" divider. Placement only:
 * whether an option can be picked comes from its `canAssign` flag alone.
 */
export function splitAssignableRoles(
	roles: AssignableRole[],
	callerRank: number
): AssignableRoleGroups {
	return {
		atOrAbove: roles.filter((role) => role.rank >= callerRank),
		below: roles.filter((role) => role.rank < callerRank)
	};
}

/** Whether any role in the assign list can be assigned. */
export function hasAssignableRole(roles: AssignableRole[]): boolean {
	return roles.some((role) => role.canAssign);
}
