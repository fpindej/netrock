/**
 * Role detail position wording: where a role sits among the other roles, the nearby levels and
 * what its place means for its users, all in words. Display only: levels group roles by equal
 * `rank` as on the roles page, and no rank number is ever shown. What the caller may change comes
 * from the server flags; nothing here decides it.
 */

import * as m from '#lib/paraglide/messages.js';
import { getLocale } from '#lib/paraglide/runtime.js';
import type { AdminRole } from '#lib/types/index.ts';
import { formatRoleNamesAnd, formatRoleNamesOr } from './role-placement';
import { isCallerRankRole } from './role-ladder';
import { isPlatformScope } from './roles';

/** The role a position is described for, as the role detail returns it. */
export type PositionedRole = Pick<AdminRole, 'id' | 'name' | 'rank' | 'scope' | 'heldByCaller'>;

/** How many levels the position list shows on either side of the role's own level. */
const NEARBY_LEVELS = 2;

/**
 * How many roles a summary part or a level row names before it counts the rest, so a crowded
 * level (every new role starts on No authority) keeps the card short.
 */
const NAMED_ROLES = 3;

/** Joins role names with "and", naming the first few and counting the rest ("A, B, C +2 more"). */
function formatCappedNames(names: string[]): string {
	if (names.length <= NAMED_ROLES) return formatRoleNamesAnd(names);
	// The "more" text carries its own conjunction in Czech, so the named ones are a plain list.
	const list = new Intl.ListFormat(getLocale(), { type: 'unit', style: 'short' }).format(
		names.slice(0, NAMED_ROLES)
	);
	return `${list} ${m.admin_roles_moreCount({ count: names.length - NAMED_ROLES })}`;
}

/** Whether a role sits on the tenant No authority level (rank 0). */
export function isNoAuthority(role: PositionedRole): boolean {
	return !isPlatformScope(role.scope) && role.rank <= 0;
}

/** Every role but the described one, in the server's order. */
function otherRoles(roles: AdminRole[], role: PositionedRole): AdminRole[] {
	return roles.filter((other) => other.id !== role.id);
}

/** The other roles in the role's scope (platform or tenant). */
function sameScope(roles: AdminRole[], role: PositionedRole): AdminRole[] {
	const platform = isPlatformScope(role.scope);
	return otherRoles(roles, role).filter((other) => isPlatformScope(other.scope) === platform);
}

/** The names of roles. */
function namesOf(roles: AdminRole[]): string[] {
	return roles.map((role) => role.name);
}

/** The roles at exactly `rank`. */
function rolesAt(roles: AdminRole[], rank: number): AdminRole[] {
	return roles.filter((role) => role.rank === rank);
}

/** The nearest rank of `roles` above (`direction` 1) or below (-1) `rank`, if any. */
function nearestRank(roles: AdminRole[], rank: number, direction: 1 | -1): number | undefined {
	const ranks = roles
		.map((role) => role.rank)
		.filter((other) => (direction === 1 ? other > rank : other < rank));
	if (ranks.length === 0) return undefined;
	return direction === 1 ? Math.min(...ranks) : Math.max(...ranks);
}

/**
 * The role's place in words, as short parts the card joins with " · ": "Below A · Above B",
 * "Same level as X · Below A · Above B", "Highest level · Above every tenant role" or
 * "No authority". Neighbours come from the role's own scope, as in the Move dialog: a tenant role
 * at the top of the tenant levels is "Below the platform roles", a platform role at the bottom of
 * the platform levels is "Above every tenant role", and a tenant role with no level under it sits
 * "Above No authority".
 */
export function getRolePositionSummary(roles: AdminRole[], role: PositionedRole): string[] {
	const rank = role.rank;
	const scoped = sameScope(roles, role);
	if (isNoAuthority(role)) return [m.admin_roles_noAuthority()];

	const parts: string[] = [];
	const tied = namesOf(rolesAt(scoped, rank));
	if (tied.length > 0)
		parts.push(m.admin_roles_positionSameLevel({ roles: formatCappedNames(tied) }));

	const platform = isPlatformScope(role.scope);
	const aboveRank = nearestRank(scoped, rank, 1);
	if (aboveRank !== undefined) {
		parts.push(
			m.admin_roles_positionBelow({
				roles: formatCappedNames(namesOf(rolesAt(scoped, aboveRank)))
			})
		);
	} else if (!platform && roles.some((other) => isPlatformScope(other.scope))) {
		parts.push(m.admin_roles_positionBelowPlatform());
	} else {
		parts.push(m.admin_roles_positionHighest());
	}

	// A tenant role's levels end at No authority, which the summary names instead of its roles.
	const lower = platform ? scoped : scoped.filter((other) => other.rank > 0);
	const belowRank = nearestRank(lower, rank, -1);
	if (belowRank !== undefined) {
		parts.push(
			m.admin_roles_positionAbove({ roles: formatCappedNames(namesOf(rolesAt(lower, belowRank))) })
		);
	} else {
		parts.push(
			platform
				? m.admin_roles_positionAboveTenant()
				: m.admin_roles_positionAbove({ roles: m.admin_roles_noAuthority() })
		);
	}
	return parts;
}

/** One row of the position list: a level near the role, top to bottom. */
export interface PositionLevel {
	/** A stable key for the row; never shown. */
	key: string;
	/** The tenant No authority level, always the last row of a tenant role's list. */
	noAuthority: boolean;
	/**
	 * The first few other roles on the level, in the server's order; the described role is left
	 * out.
	 */
	roles: AdminRole[];
	/** How many other roles on the level are not named. */
	moreCount: number;
	/** Whether the described role sits on this level. */
	isOwn: boolean;
	/** Whether the described role sits on this level and carries the "You" pin. */
	ownPinned: boolean;
	/**
	 * Whether the caller's level is this one only through a role that is not named (past the
	 * named ones): the "You" badge then closes the row instead of sitting beside a role's name.
	 * Named roles carry their own badge (`isCallerRankRole`), as on the roles page.
	 */
	callerUnnamed: boolean;
}

/** The levels around a role, and whether more levels are left out above or below. */
export interface RolePositionList {
	levels: PositionLevel[];
	moreAbove: boolean;
	moreBelow: boolean;
}

/**
 * The levels of the role's scope around its own, highest first: up to two levels above and below
 * it, and for a tenant role the No authority level last, always (as on the roles page). The caller
 * level is marked as on the roles page: a held role at the caller pin rank (`getCallerPinRank`).
 */
export function getRolePositionList(
	roles: AdminRole[],
	role: PositionedRole,
	pinRank: number | undefined
): RolePositionList {
	const platform = isPlatformScope(role.scope);
	const scoped = sameScope(roles, role);
	const ownRank = role.rank;
	const ownPinned = isCallerRankRole(role, pinRank);
	const toLevel = (
		key: string,
		noAuthority: boolean,
		members: AdminRole[],
		isOwn: boolean
	): PositionLevel => {
		const named = members.slice(0, NAMED_ROLES);
		const pins = (member: AdminRole) => isCallerRankRole(member, pinRank);
		const namesCaller = (isOwn && ownPinned) || named.some(pins);
		return {
			key,
			noAuthority,
			roles: named,
			moreCount: Math.max(0, members.length - NAMED_ROLES),
			isOwn,
			ownPinned: isOwn && ownPinned,
			callerUnnamed: !namesCaller && members.slice(NAMED_ROLES).some(pins)
		};
	};

	const ownOnUpper = platform || ownRank > 0;
	const upperRanks = new Set(
		scoped.map((other) => other.rank).filter((rank) => platform || rank > 0)
	);
	if (ownOnUpper) upperRanks.add(ownRank);
	const upper = [...upperRanks]
		.sort((a, b) => b - a)
		.map((rank, index): PositionLevel =>
			toLevel(`level-${index}`, false, rolesAt(scoped, rank), ownOnUpper && rank === ownRank)
		);

	// The window centres on the own level; a role on No authority sits under every upper level.
	const ownIndex = ownOnUpper ? upper.findIndex((level) => level.isOwn) : upper.length;
	const start = Math.max(0, ownIndex - NEARBY_LEVELS);
	const end = Math.min(upper.length, ownIndex + NEARBY_LEVELS + 1);
	const levels = upper.slice(start, end);

	if (!platform) {
		const members = scoped.filter((other) => other.rank <= 0);
		levels.push(toLevel('no-authority', true, members, !ownOnUpper));
	}
	return { levels, moreAbove: start > 0, moreBelow: end < upper.length };
}

/** What the role's place means for its users, in words. */
export interface RolePositionImpact {
	/** Whom its users outrank. */
	outranks: string;
	/** Who can manage its users, or `undefined` when no role is above it. */
	managedBy?: string;
}

/**
 * Whom the role's users outrank (users whose highest role is lower, in any scope) and, as an
 * example, which roles directly above can manage them. Rank 0 outranks no one; a role with no
 * role below it outranks only users without roles. Display only: managing a user also takes the
 * matching permissions, which the server checks.
 */
export function getRolePositionImpact(
	roles: AdminRole[],
	role: PositionedRole
): RolePositionImpact {
	const name = role.name;
	const rank = role.rank;
	const others = otherRoles(roles, role);
	const below = namesOf(
		others.filter((other) => other.rank < rank).sort((a, b) => b.rank - a.rank)
	);

	let outranks: string;
	if (rank <= 0) outranks = m.admin_roles_positionOutranksNoOne({ role: name });
	else if (below.length === 0) outranks = m.admin_roles_positionOutranksRoleless({ role: name });
	else outranks = m.admin_roles_positionOutranks({ role: name, roles: formatRoleNamesOr(below) });

	const aboveRank = nearestRank(others, rank, 1);
	const managedBy =
		aboveRank === undefined
			? undefined
			: m.admin_roles_positionManagedBy({
					role: name,
					roles: formatRoleNamesOr(namesOf(rolesAt(others, aboveRank)))
				});
	return { outranks, managedBy };
}
