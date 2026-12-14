/**
 * Roles page ladder: levels, status labels and marker placement for the roles list. The page
 * shows order, never rank numbers: roles sharing a rank form one level. The status pill, its lock
 * reason and the caller pin are shared with the role detail page. Every lock comes from the
 * server flags on each role (`canManage`, `lockReason`, `heldByCaller`, `missingPermissions`)
 * and the caller's place from the caller authority (`GET /api/v1/admin/roles/authority`);
 * nothing here decides what the caller may change.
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

/**
 * Names the permissions a role grants that the caller does not hold, in the app language: the
 * first two, then a count of the rest. Shared by the role status labels and the user detail
 * assign list.
 */
export function formatMissingPermissions(missing: string[]): string {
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

/** The badge variant of each {@link RoleStatus} pill, the same on the roles page and role detail. */
export const ROLE_STATUS_BADGE_VARIANTS = {
	canManage: 'successSoft',
	viewOnly: 'secondary',
	locked: 'outline'
} as const satisfies Record<RoleStatus, string>;

/** The role detail status pill and the reason line under it, as on the roles page. */
export interface RoleDetailStatus {
	status: RoleStatus;
	/** The pill text (`getRoleStatusText`). */
	text: string;
	/** The muted line explaining the status (`getRoleStatusLabel`), if any. */
	reason?: string;
}

/**
 * The role detail status pill. A caller whose session lacks `roles.manage` only views, whatever
 * the server flags say, and the reason says so; otherwise the pill and its reason are the ones
 * the roles page shows for the role, and Locked without a reason when there is no role.
 */
export function getRoleDetailStatus(
	role: AdminRole | undefined,
	hasRolesManage: boolean
): RoleDetailStatus {
	if (!hasRolesManage) {
		return {
			status: 'viewOnly',
			text: getRoleStatusText('viewOnly'),
			reason: m.admin_roles_reasonRolesManageNotHeld()
		};
	}
	if (!role) return { status: 'locked', text: getRoleStatusText('locked') };
	const status = getRoleStatus(role);
	return { status, text: getRoleStatusText(status), reason: getRoleStatusLabel(role) };
}

/** One level of the ladder: the roles sharing a rank, in the server's order (by name). */
export type RoleLevel = AdminRole[];

/**
 * The roles list as ladder levels. Display only: the levels group roles by equal `rank` so the
 * page can show order without numbers; every lock still comes from the server flags.
 */
export interface RoleLadderLevels {
	/** Platform scope levels, highest first. */
	platform: RoleLevel[];
	/** Tenant scope levels above No authority, highest first. */
	tenant: RoleLevel[];
	/** The tenant roles at rank 0: the No authority level, always shown last, even when empty. */
	noAuthority: AdminRole[];
}

/** Groups roles into levels of equal rank, highest first, keeping the list order inside a level. */
export function groupRolesIntoLevels(roles: AdminRole[]): RoleLevel[] {
	const levels = new Map<number, AdminRole[]>();
	for (const role of roles) {
		const rank = role.rank ?? 0;
		const level = levels.get(rank) ?? [];
		level.push(role);
		levels.set(rank, level);
	}
	return [...levels].sort(([a], [b]) => b - a).map(([, level]) => level);
}

/** Splits the roles list into the ladder's platform levels, tenant levels and No authority. */
export function getRoleLadderLevels(roles: AdminRole[]): RoleLadderLevels {
	const platform = roles.filter((role) => isPlatformScope(role.scope));
	const tenant = roles.filter((role) => !isPlatformScope(role.scope));
	return {
		platform: groupRolesIntoLevels(platform),
		tenant: groupRolesIntoLevels(tenant.filter((role) => (role.rank ?? 0) > 0)),
		noAuthority: tenant.filter((role) => (role.rank ?? 0) <= 0)
	};
}

/**
 * Where the "You are here" marker sits: after `index` levels of a section, or after the No
 * authority level for a caller without authority.
 */
export type YouAreHerePlacement =
	{ section: 'platform' | 'tenant'; index: number } | { section: 'noAuthority' };

/** The rank of a level (every role on it shares one). */
function levelRank(level: RoleLevel): number {
	return level[0]?.rank ?? 0;
}

/** The number of leading levels at or above `rank`. */
function countLevelsAtOrAbove(levels: RoleLevel[], rank: number): number {
	return levels.findLastIndex((level) => levelRank(level) >= rank) + 1;
}

/**
 * Places the "You are here" marker right after the caller's level, so every role above it is one
 * the caller cannot manage by rank and a tie is never split. A caller as high as a platform role
 * gets it in the platform section, a caller without authority after the No authority level, and
 * everyone else in the tenant section.
 */
export function getYouAreHerePlacement(
	levels: RoleLadderLevels,
	callerRank: number
): YouAreHerePlacement {
	if (callerRank <= 0) return { section: 'noAuthority' };
	const reachesPlatform = levels.platform.some((level) => levelRank(level) <= callerRank);
	return reachesPlatform
		? { section: 'platform', index: countLevelsAtOrAbove(levels.platform, callerRank) }
		: { section: 'tenant', index: countLevelsAtOrAbove(levels.tenant, callerRank) };
}

/**
 * The rank whose held roles carry the "You" pin on the ladder: the caller authority rank, or the
 * highest rank among the held roles when the authority did not load. `undefined` when neither is
 * known, so no role is pinned. Only places the pin; it never decides what the caller may change.
 */
export function getCallerPinRank(
	roles: AdminRole[],
	authority: CallerRoleAuthority | null | undefined
): number | undefined {
	if (authority) return authority.rank ?? 0;
	const heldRanks = roles.filter((role) => role.heldByCaller).map((role) => role.rank ?? 0);
	return heldRanks.length > 0 ? Math.max(...heldRanks) : undefined;
}

/** Whether a role gets the "You" pin: a held role at the caller pin rank. */
export function isCallerRankRole(
	role: Pick<AdminRole, 'heldByCaller' | 'rank'>,
	pinRank: number | undefined
): boolean {
	return role.heldByCaller === true && pinRank !== undefined && (role.rank ?? 0) === pinRank;
}

/**
 * Whether the roles page offers Move for a role: a custom tenant role the server says the caller
 * can manage. System and platform roles keep a fixed level. The server checks every place again.
 */
export function canMoveRole(role: AdminRole): boolean {
	return role.canManage === true && !role.isSystem && !isPlatformScope(role.scope);
}

/**
 * Whether a role shows the "Fixed level · roles can join it" hint: a built-in tenant role below
 * the caller, so the Move dialog can offer its level. A built-in role on the caller's level or
 * above keeps a fixed level too, but the caller can never move a role there, so the hint would
 * promise a place the dialog does not offer.
 */
export function showsFixedLevelHint(role: AdminRole): boolean {
	return (
		role.isSystem === true &&
		!isPlatformScope(role.scope) &&
		role.lockReason !== 'RankAboveCaller' &&
		role.lockReason !== 'RankEqualsCaller'
	);
}
