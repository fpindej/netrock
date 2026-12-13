/**
 * Roles page rank ladder: grouping, status labels and marker placement for the roles list.
 * Every lock comes from the server flags on each role (`canManage`, `lockReason`,
 * `heldByCaller`, `missingPermissions`) and every rank limit from the caller authority
 * (`GET /api/v1/admin/roles/authority`); nothing here decides what the caller may change.
 */

import * as m from '$lib/paraglide/messages';
import { getLocale } from '$lib/paraglide/runtime';
import type { AdminRole, CallerRoleAuthority, RoleLockReason } from '$lib/types';
import { isPlatformScope } from './roles';

/** A role's permissions under one category, such as `users` with `view` and `manage`. */
export interface PermissionsByCategory {
	category: string;
	actions: string[];
}

/**
 * Groups permission values by the part before the first dot (`users.view` goes to `users`),
 * in the order they first appear. Underscores in an action read as spaces.
 */
export function groupPermissions(permissions: string[]): PermissionsByCategory[] {
	const groups = new Map<string, string[]>();
	for (const permission of permissions) {
		const dotIndex = permission.indexOf('.');
		const category = dotIndex > 0 ? permission.slice(0, dotIndex) : permission;
		const action = dotIndex > 0 ? permission.slice(dotIndex + 1) : permission;
		const actions = groups.get(category) ?? [];
		actions.push(action.replaceAll('_', ' '));
		groups.set(category, actions);
	}
	return [...groups].map(([category, actions]) => ({ category, actions }));
}

/** The status pill of a role on the ladder. */
export type RoleStatus = 'canManage' | 'viewOnly' | 'locked';

/**
 * The status pill of a role: `canManage` from the server flag, `viewOnly` when the only thing
 * missing is the `roles.manage` permission, and `locked` for every other reason, including a
 * reason this client does not know yet (the lock reasons are an open set).
 */
export function getRoleStatus(role: AdminRole): RoleStatus {
	if (role.canManage) return 'canManage';
	return role.lockReason === 'RolesManageNotHeld' ? 'viewOnly' : 'locked';
}

/** The translated text of a {@link RoleStatus} pill. */
export function getRoleStatusText(status: RoleStatus): string {
	switch (status) {
		case 'canManage':
			return m.admin_roles_canManage();
		case 'viewOnly':
			return m.admin_roles_viewOnly();
		default:
			return m.admin_roles_locked();
	}
}

/** How many missing permissions the lock reason names before it summarizes the rest. */
const NAMED_MISSING_PERMISSIONS = 2;

/** Names the permissions a role grants that the caller does not hold, in the app language. */
function formatMissingPermissions(missing: string[]): string {
	const locale = getLocale();
	const named = missing.slice(0, NAMED_MISSING_PERMISSIONS);
	const rest = missing.length - named.length;
	if (rest === 0) {
		return new Intl.ListFormat(locale, { type: 'conjunction' }).format(named);
	}
	// The "more" text carries its own conjunction in Czech ("a 3 další"), so the named ones are
	// joined as a plain list.
	const list = new Intl.ListFormat(locale, { type: 'unit', style: 'short' }).format(named);
	return `${list} ${m.admin_roles_moreCount({ count: rest })}`;
}

/**
 * The explanation of each lock reason. Typed against the generated enum so that a value the API
 * adds fails `pnpm run check` until it is explained here.
 */
const LOCK_REASON_LABELS: Record<RoleLockReason, (role: AdminRole) => string> = {
	RankAboveCaller: () => m.admin_roles_reasonRankAbove(),
	RankEqualsCaller: () => m.admin_roles_reasonRankEqual(),
	PermissionsNotHeld: (role) => {
		const missing = role.missingPermissions ?? [];
		// An empty list with this reason means the role grants every permission.
		return missing.length > 0
			? m.admin_roles_reasonPermissionsNotHeld({ permissions: formatMissingPermissions(missing) })
			: m.admin_roles_reasonPermissionsNotHeldGeneric();
	},
	RolesManageNotHeld: () => m.admin_roles_reasonRolesManageNotHeld()
};

/**
 * The line under a role's status pill explaining it, or `undefined` when a manageable custom
 * role needs no explanation. A held role the caller may still describe says so before the lock
 * reason. An unknown or missing lock reason also gives `undefined`, as the "Locked" pill already
 * says all that is known.
 */
export function getRoleStatusLabel(role: AdminRole): string | undefined {
	if (role.canManage) {
		return role.isSystem ? m.admin_roles_reasonSystemPermissionsOnly() : undefined;
	}
	if (role.heldByCaller && role.canEditDescription) return m.admin_roles_reasonHeld();

	const reason = role.lockReason;
	if (reason && Object.hasOwn(LOCK_REASON_LABELS, reason)) {
		return LOCK_REASON_LABELS[reason](role);
	}
	return undefined;
}

/** The roles list split into its two ladder sections, each in the server's order. */
export interface RolesByScope {
	platform: AdminRole[];
	tenant: AdminRole[];
}

/** Splits the roles list by scope, keeping the server's order (rank descending, then name). */
export function splitRolesByScope(roles: AdminRole[]): RolesByScope {
	return {
		platform: roles.filter((role) => isPlatformScope(role.scope)),
		tenant: roles.filter((role) => !isPlatformScope(role.scope))
	};
}

/** Where the "You are here" marker sits: a ladder section and the index it is inserted at. */
export interface YouAreHerePlacement {
	section: keyof RolesByScope;
	/** The marker goes before the role at this index of the section, or last when it is the length. */
	index: number;
}

/** The number of leading roles of a section ranked at or above `rank`. */
function countAtOrAbove(roles: AdminRole[], rank: number): number {
	return roles.findLastIndex((role) => (role.rank ?? 0) >= rank) + 1;
}

/**
 * Places the "You are here" marker right after the last role ranked at or above the caller, so
 * every role above it is one the caller cannot manage by rank and ties stay above it. A caller
 * ranked as high as a platform role gets it in the platform section; everyone else in the tenant
 * section, which also covers a caller at rank 0 (the marker then sits below every role).
 */
export function getYouAreHerePlacement(
	sections: RolesByScope,
	callerRank: number
): YouAreHerePlacement {
	const reachesPlatform = sections.platform.some((role) => (role.rank ?? 0) <= callerRank);
	return reachesPlatform
		? { section: 'platform', index: countAtOrAbove(sections.platform, callerRank) }
		: { section: 'tenant', index: countAtOrAbove(sections.tenant, callerRank) };
}

/**
 * The rank whose held roles carry the "Your rank" pin on the ladder rail: the caller authority
 * rank, or the highest rank among the held roles when the authority did not load. `undefined`
 * when neither is known, so no role is pinned. Only places the marker; it never decides what
 * the caller may change.
 */
export function getCallerPinRank(
	roles: AdminRole[],
	authority: CallerRoleAuthority | null | undefined
): number | undefined {
	if (authority) return authority.rank ?? 0;
	const heldRanks = roles.filter((role) => role.heldByCaller).map((role) => role.rank ?? 0);
	return heldRanks.length > 0 ? Math.max(...heldRanks) : undefined;
}

/** Whether a role gets the "Your rank" pin: a held role at the caller pin rank. */
export function isCallerRankRole(role: AdminRole, pinRank: number | undefined): boolean {
	return role.heldByCaller === true && pinRank !== undefined && (role.rank ?? 0) === pinRank;
}

/** The banner's "You can manage {count} of the {total} roles below" numbers. */
export interface ManageCount {
	/** Roles the server says the caller can manage. */
	count: number;
	/** Roles ranked below the caller. */
	total: number;
}

/** Counts the roles the caller can manage, out of the roles ranked below them. */
export function getManageCount(roles: AdminRole[], callerRank: number): ManageCount {
	return {
		count: roles.filter((role) => role.canManage).length,
		total: roles.filter((role) => (role.rank ?? 0) < callerRank).length
	};
}

/**
 * The built-in roles with their ranks, lowest first (for example `User 100, Admin 200,
 * Superuser 300`), for the rules panel. Taken from the roles list, so it follows the server's
 * definitions, platform roles included.
 */
export function formatBuiltInRoleRanks(roles: AdminRole[]): string {
	return roles
		.filter((role) => role.isSystem && role.name)
		.map((role) => ({ name: role.name ?? '', rank: role.rank ?? 0 }))
		.sort((a, b) => a.rank - b.rank)
		.map((role) => `${role.name} ${role.rank}`)
		.join(', ');
}

/** The highest rank a custom role can have under a tenant rank ceiling (which is exclusive). */
export function getHighestCustomRank(tenantRankCeiling: number | null | undefined): number | null {
	return tenantRankCeiling === null || tenantRankCeiling === undefined
		? null
		: tenantRankCeiling - 1;
}

/** Which hint the create role dialog shows under the rank field. */
export type NewRoleRankHint = 'allowed' | 'allowedCeiling' | 'zeroOnly';

/** The ranks the caller may give a new role, from the server's `newRoleRankRange`. */
export interface NewRoleRankLimit {
	min: number;
	max: number;
	hint: NewRoleRankHint;
}

/**
 * The ranks the create role dialog accepts, or `undefined` when the caller authority did not
 * load (the server then has the only say). A null range, or one ending at 0, allows rank 0 only.
 */
export function getNewRoleRankLimit(
	authority: CallerRoleAuthority | null | undefined
): NewRoleRankLimit | undefined {
	if (!authority) return undefined;
	const range = authority.newRoleRankRange;
	const min = range?.min ?? 0;
	const max = range?.max ?? 0;
	if (!range || max <= 0) return { min: 0, max: 0, hint: 'zeroOnly' };
	return { min, max, hint: range.limitedByCeiling ? 'allowedCeiling' : 'allowed' };
}

/** Whether a parsed rank is inside the limit; any rank passes when the limit is unknown. */
export function isRankWithinLimit(rank: number, limit: NewRoleRankLimit | undefined): boolean {
	return limit === undefined || (rank >= limit.min && rank <= limit.max);
}
