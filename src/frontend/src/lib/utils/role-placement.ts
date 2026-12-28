/**
 * Move dialog wording: labels, lock reasons and the plain-words preview for the places
 * `GET /api/v1/admin/roles/{id}/placements` offers. Display only: which places are open comes
 * from each option's `canPlace` and `lockReason`, and the server picks the rank. The level names
 * and the preview are read from the roles list, never from rank arithmetic the server would not
 * agree with.
 */

import * as m from '#lib/paraglide/messages';
import { getLocale } from '#lib/paraglide/runtime';
import type {
	AdminRole,
	RolePlacementLockReason,
	RolePlacementOption,
	WorkspaceRole
} from '#lib/types';
import { isPlatformScoped } from './roles';

/** A single catalog per ladder. Legacy tenant rows in the platform catalog remain excluded. */
export type PlacementRole = AdminRole | WorkspaceRole;

/** The role being moved: its id (left out of every level) and its name for the copy. */
export type MovedRole = Pick<AdminRole, 'id' | 'name'>;

/** How many role names a list in the preview names before it counts the rest. */
const NAMED_ROLES = 3;

/** Joins names (roles, permission groups) with "and" in the app language ("A, B, and C"). */
export function formatRoleNamesAnd(names: string[]): string {
	return new Intl.ListFormat(getLocale(), { type: 'conjunction' }).format(names);
}

/** Joins role names with "or" in the app language, naming the first few and counting the rest. */
export function formatRoleNamesOr(names: string[]): string {
	const named = names.slice(0, NAMED_ROLES);
	const rest = names.length - named.length;
	if (rest === 0) return new Intl.ListFormat(getLocale(), { type: 'disjunction' }).format(named);
	const list = new Intl.ListFormat(getLocale(), { type: 'unit', style: 'short' }).format(named);
	return `${list} ${m.admin_roles_moreCount({ count: rest })}`;
}

/** The local or platform roles other than the moved one: the roles a place is relative to. */
function otherLadderRoles(roles: PlacementRole[], moved: MovedRole): PlacementRole[] {
	return roles.filter(
		(role) => role.id !== moved.id && (!('scope' in role) || isPlatformScoped(role))
	);
}

/** Discard places whose anchor cannot be identified as a platform role in this catalog. */
export function getPlatformPlacements(
	options: RolePlacementOption[],
	roles: AdminRole[]
): RolePlacementOption[] {
	const ids = new Set(roles.filter(isPlatformScoped).map((role) => role.id));
	return options.filter((option) => !option.anchorRoleId || ids.has(option.anchorRoleId));
}

/** The names of the roles on the anchor's level, the moved role left out, by list order. */
function anchorLevelNames(
	option: RolePlacementOption,
	roles: PlacementRole[],
	moved: MovedRole
): string[] {
	const others = otherLadderRoles(roles, moved);
	const anchor = others.find((role) => role.id === option.anchorRoleId);
	if (!anchor) return [];
	return others.filter((role) => role.rank === anchor.rank).map((role) => role.name);
}

/** The rank of the anchor in the roles list, or `undefined` when the list does not have it. */
function anchorRank(option: RolePlacementOption, roles: PlacementRole[]): number | undefined {
	return roles.find(
		(role) => (!('scope' in role) || isPlatformScoped(role)) && role.id === option.anchorRoleId
	)?.rank;
}

/** The names on the nearest level above (`direction` 1) or below (-1) a rank, above rank 0. */
function neighbourLevelNames(
	roles: PlacementRole[],
	moved: MovedRole,
	rank: number,
	direction: 1 | -1
): string[] {
	const ranks = otherLadderRoles(roles, moved)
		.map((role) => role.rank)
		.filter((other) => other > 0 && (direction === 1 ? other > rank : other < rank));
	if (ranks.length === 0) return [];
	const nearest = direction === 1 ? Math.min(...ranks) : Math.max(...ranks);
	return otherLadderRoles(roles, moved)
		.filter((role) => role.rank === nearest)
		.map((role) => role.name);
}

/** What kind of row an option is in the Move dialog. */
export type PlacementOptionKind = 'level' | 'gap' | 'noAuthority' | 'ownLevel';

/** The kind of row an option is: join a level, a new level in a gap, No authority, or its own level. */
export function getPlacementOptionKind(option: RolePlacementOption): PlacementOptionKind {
	switch (option.placement) {
		case 'NoAuthority':
			return 'noAuthority';
		case 'Above':
		case 'Below':
			return 'gap';
		default:
			// SameAs without an anchor is the level a role sits on alone.
			return option.anchorRoleId ? 'level' : 'ownLevel';
	}
}

/** The visible label of an option row: "Join X and Y", "New level here", ... */
export function getPlacementOptionLabel(
	option: RolePlacementOption,
	roles: PlacementRole[],
	moved: MovedRole
): string {
	switch (getPlacementOptionKind(option)) {
		case 'noAuthority':
			return m.admin_roles_placementJoin({ roles: m.admin_roles_noAuthority() });
		case 'gap':
			return m.admin_roles_placementNewLevel();
		case 'ownLevel':
			return m.admin_roles_placementOwnLevel();
		default:
			return m.admin_roles_placementJoin({
				roles: formatRoleNamesAnd(anchorLevelNames(option, roles, moved))
			});
	}
}

/**
 * Where a "New level here" row is, for screen readers, which do not see the rows around it:
 * "above X" or "below X and Y". `undefined` for every other kind of row.
 */
export function getPlacementGapContext(
	option: RolePlacementOption,
	roles: PlacementRole[],
	moved: MovedRole
): string | undefined {
	if (getPlacementOptionKind(option) !== 'gap') return undefined;
	const roleNames =
		formatRoleNamesAnd(anchorLevelNames(option, roles, moved)) || m.admin_roles_noAuthority();
	return option.placement === 'Above'
		? m.admin_roles_placementGapAbove({ roles: roleNames })
		: m.admin_roles_placementGapBelow({ roles: roleNames });
}

/**
 * Why each place is locked. Typed against the generated enum so that a value the API adds fails
 * `pnpm run check` until it is explained here. `CurrentPosition` reads as "Current", as the row
 * is where the role already is.
 */
const PLACEMENT_LOCK_REASON_LABELS: Record<RolePlacementLockReason, () => string> = {
	RolesManageNotHeld: () => m.admin_roles_reasonRolesManageNotHeld(),
	SystemRoleFixed: () => m.admin_roles_placementReasonSystemRoleFixed(),
	RankAtOrAboveCaller: () => m.admin_roles_placementReasonRoleAtOrAboveYou(),
	PermissionsNotHeld: () => m.admin_roles_reasonPermissionsNotHeldGeneric(),
	CurrentPosition: () => m.admin_roles_placementCurrent(),
	AtOrAboveCallerRank: () => m.admin_roles_placementReasonAtOrAboveYou(),
	HoldersNotVerified: () => m.admin_roles_placementReasonHoldersNotVerified(),
	NoRoom: () => m.admin_roles_placementReasonNoRoom()
};

/**
 * Why a place cannot be chosen, or `undefined` when it can. A missing or unknown reason on a
 * locked place reads as "Locked": the reasons are an open set.
 */
export function getPlacementLockLabel(option: RolePlacementOption): string | undefined {
	if (option.canPlace) return undefined;
	const reason = option.lockReason;
	if (reason && Object.hasOwn(PLACEMENT_LOCK_REASON_LABELS, reason)) {
		return PLACEMENT_LOCK_REASON_LABELS[reason]();
	}
	return m.admin_roles_locked();
}

/** One row of the Move dialog: a place, or the summary of the places at or above the caller. */
export type PlacementRow =
	| { kind: 'option'; index: number; option: RolePlacementOption }
	| { kind: 'aboveYou'; names: string[] };

/**
 * The rows of the Move dialog, top to bottom. The leading places locked as at or above the
 * caller's level collapse into one summary row naming their levels, so the list stays short;
 * every other option keeps its own row and its index in the server's list.
 */
export function getPlacementRows(
	options: RolePlacementOption[],
	roles: PlacementRole[],
	moved: MovedRole
): PlacementRow[] {
	const leading = options.findIndex((option) => option.lockReason !== 'AtOrAboveCallerRank');
	const collapsed = leading === -1 ? options.length : leading;
	const rows: PlacementRow[] = [];
	if (collapsed > 1) {
		const names = options
			.slice(0, collapsed)
			.filter((option) => getPlacementOptionKind(option) === 'level')
			.flatMap((option) => anchorLevelNames(option, roles, moved));
		rows.push({ kind: 'aboveYou', names: [...new Set(names)] });
	}
	options.forEach((option, index) => {
		if (collapsed > 1 && index < collapsed) return;
		rows.push({ kind: 'option', index, option });
	});
	return rows;
}

/**
 * Whether the Move dialog explains the verified-email rule: some place is locked because it
 * raises the role while a user holding it has no verified email.
 */
export function needsVerifiedHoldersHint(options: RolePlacementOption[]): boolean {
	return options.some((option) => option.lockReason === 'HoldersNotVerified');
}

/** The plain-words result of a move, for the preview beside the places. */
export interface PlacementPreview {
	/** Where the role ends up: "X sits below A and above B." */
	position: string;
	/** Whose users its users will outrank, or `undefined` when no one. */
	outranks?: string;
	/** How many other roles shift to make room, or `undefined` when none. */
	respacing?: string;
}

/** The roles on levels below a rank, rank 0 included, by list order. */
function namesBelow(roles: PlacementRole[], moved: MovedRole, rank: number, inclusive: boolean) {
	return otherLadderRoles(roles, moved)
		.filter((role) => (inclusive ? role.rank <= rank : role.rank < rank))
		.map((role) => role.name);
}

/**
 * Describes the result of moving a role to a place, from the option and the roles list only.
 * Display only: the server decides the rank and whether the move is allowed.
 */
export function getPlacementPreview(
	option: RolePlacementOption,
	roles: PlacementRole[],
	moved: MovedRole
): PlacementPreview {
	const role = moved.name;
	const respacedCount = option.respacedRoleCount;
	const respacing =
		respacedCount > 0 ? m.admin_roles_placementRespacing({ count: respacedCount }) : undefined;

	if (option.placement === 'NoAuthority') {
		return { position: m.admin_roles_placementPreviewNoAuthority({ role }), respacing };
	}

	const rank = anchorRank(option, roles);
	const level = anchorLevelNames(option, roles, moved);
	let position: string;
	let outranked: string[] = [];

	if (option.placement === 'SameAs') {
		position = m.admin_roles_placementPreviewJoin({ role, roles: formatRoleNamesAnd(level) });
		if (rank !== undefined) outranked = namesBelow(roles, moved, rank, false);
	} else {
		const above =
			option.placement === 'Above'
				? rank === undefined
					? []
					: neighbourLevelNames(roles, moved, rank, 1)
				: level;
		const below =
			option.placement === 'Above'
				? level
				: rank === undefined
					? []
					: neighbourLevelNames(roles, moved, rank, -1);
		const belowText = below.length > 0 ? formatRoleNamesAnd(below) : m.admin_roles_noAuthority();
		position =
			above.length > 0
				? m.admin_roles_placementPreviewBetween({
						role,
						above: formatRoleNamesAnd(above),
						below: belowText
					})
				: m.admin_roles_placementPreviewAbove({ role, below: belowText });
		if (rank !== undefined)
			outranked = namesBelow(roles, moved, rank, option.placement === 'Above');
	}

	return {
		position,
		outranks:
			outranked.length > 0
				? m.admin_roles_placementPreviewOutranks({ roles: formatRoleNamesOr(outranked) })
				: undefined,
		respacing
	};
}
