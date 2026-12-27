import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import * as m from '#lib/paraglide/messages';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import type { AdminRole, RolePlacementLockReason, RolePlacementOption } from '#lib/types';
import {
	getPlacementGapContext,
	getPlacementLockLabel,
	getPlacementOptionKind,
	getPlacementOptionLabel,
	getPlacementPreview,
	getPlacementRows,
	getPlatformPlacements,
	needsVerifiedHoldersHint
} from './role-placement';

/** Creates a platform role as the roles list returns it. */
function makeRole(name: string, rank: number, overrides: Partial<AdminRole> = {}): AdminRole {
	return {
		id: `id-${name}`,
		name,
		rank,
		isSystem: false,
		scope: 'Platform',
		userCount: 0,
		permissions: [],
		grantsAllPermissions: false,
		canManage: false,
		canEditDescription: false,
		heldByCaller: false,
		missingPermissions: [],
		...overrides
	};
}

// The mock's catalog, in the server's order (rank descending, then name), seen by RoleManager
// while moving Auditor, which sits alone between Helpdesk/Support and User.
const ROLES: AdminRole[] = [
	makeRole('Superuser', 300, { isSystem: true, scope: 'Platform' }),
	makeRole('Admin', 200, { isSystem: true }),
	makeRole('BillingAdmin', 180),
	makeRole('RoleManager', 150),
	makeRole('Helpdesk', 120),
	makeRole('Support', 120),
	makeRole('Auditor', 110),
	makeRole('User', 100, { isSystem: true }),
	makeRole('ReportsBot', 0)
];
const AUDITOR = { id: 'id-Auditor', name: 'Auditor' };

/** Creates a place: open unless a lock reason is given. */
function place(
	placement: RolePlacementOption['placement'],
	anchor: string | null,
	overrides: Partial<RolePlacementOption> = {}
): RolePlacementOption {
	return {
		anchorRoleId: anchor ? `id-${anchor}` : null,
		anchorRoleName: anchor,
		placement,
		canPlace: overrides.lockReason ? false : true,
		lockReason: null,
		isCurrent: false,
		respacedRoleCount: 0,
		...overrides
	};
}

const aboveYou = { lockReason: 'AtOrAboveCallerRank' as const };
const OPTIONS: RolePlacementOption[] = [
	place('Above', 'Admin', aboveYou),
	place('SameAs', 'Admin', aboveYou),
	place('Below', 'Admin', aboveYou),
	place('SameAs', 'BillingAdmin', aboveYou),
	place('Below', 'BillingAdmin', aboveYou),
	place('SameAs', 'RoleManager', aboveYou),
	place('Below', 'RoleManager', { lockReason: 'HoldersNotVerified' }),
	place('SameAs', 'Helpdesk'),
	place('SameAs', null, { isCurrent: true, lockReason: 'CurrentPosition' }),
	place('SameAs', 'User'),
	place('Below', 'User', { respacedRoleCount: 2 }),
	place('NoAuthority', null)
];

/** The option at an index of `OPTIONS`. */
function option(index: number): RolePlacementOption {
	const found = OPTIONS[index];
	if (!found) throw new Error(`No option at ${index}`);
	return found;
}

const originalGetLocale = getLocale;

beforeEach(() => {
	overwriteGetLocale(() => 'en');
});

afterEach(() => {
	overwriteGetLocale(originalGetLocale);
});

describe('getPlacementOptionKind', () => {
	it('tells levels, gaps, its own level and No authority apart', () => {
		expect(OPTIONS.map(getPlacementOptionKind).slice(6)).toEqual([
			'gap',
			'level',
			'ownLevel',
			'level',
			'gap',
			'noAuthority'
		]);
	});
});

describe('getPlacementOptionLabel', () => {
	it('names every role of the level it joins, the moved role left out', () => {
		expect(getPlacementOptionLabel(option(7), ROLES, AUDITOR)).toBe('Join Helpdesk and Support');
	});

	it('leaves the moved role out of a level it shares', () => {
		const tied = [...ROLES, makeRole('Auditor', 120)].filter((role) => role.rank !== 110);
		const own = place('SameAs', 'Helpdesk', { isCurrent: true, lockReason: 'CurrentPosition' });
		expect(getPlacementOptionLabel(own, tied, AUDITOR)).toBe('Join Helpdesk and Support');
	});

	it('discards missing and historical anchors, keeping unanchored options', () => {
		const legacy = makeRole('Legacy', 120, { scope: 'Tenant' });
		const roles = [...ROLES, legacy];
		const places = [place('SameAs', 'Legacy'), place('Above', 'Deleted'), ...OPTIONS];
		expect(getPlatformPlacements(places, roles)).toEqual(OPTIONS);
		expect(getPlacementOptionLabel(option(7), roles, AUDITOR)).toBe('Join Helpdesk and Support');
	});

	it('labels gaps, its own level and No authority without numbers', () => {
		expect(getPlacementOptionLabel(option(6), ROLES, AUDITOR)).toBe('New level here');
		expect(getPlacementOptionLabel(option(8), ROLES, AUDITOR)).toBe('Its own level');
		expect(getPlacementOptionLabel(option(11), ROLES, AUDITOR)).toBe('Join No authority');
	});
});

describe('getPlacementGapContext', () => {
	it('says where a gap is for screen readers', () => {
		expect(getPlacementGapContext(option(6), ROLES, AUDITOR)).toBe('below RoleManager');
		expect(getPlacementGapContext(option(0), ROLES, AUDITOR)).toBe('above Admin');
	});

	it('is undefined for a row that is not a gap', () => {
		expect(getPlacementGapContext(option(7), ROLES, AUDITOR)).toBeUndefined();
	});
});

describe('getPlacementLockLabel', () => {
	it('is undefined for an open place', () => {
		expect(getPlacementLockLabel(option(7))).toBeUndefined();
	});

	it.each<[RolePlacementLockReason, string]>([
		['RolesManageNotHeld', 'Changing roles requires platform.roles.manage'],
		['SystemRoleFixed', m.admin_roles_placementReasonSystemRoleFixed()],
		['RankAtOrAboveCaller', 'This role is on your level or above'],
		['PermissionsNotHeld', 'Grants permissions you do not hold'],
		['CurrentPosition', '(current)'],
		['AtOrAboveCallerRank', 'Your level or above'],
		['HoldersNotVerified', 'Needs every user with this role to verify their email'],
		['NoRoom', 'No room: a role you cannot change is in the way']
	])('explains %s', (lockReason, text) => {
		expect(getPlacementLockLabel(place('SameAs', 'User', { lockReason }))).toBe(text);
	});

	it('reads an unknown, inherited or missing reason on a locked place as Locked', () => {
		const unknown = place('SameAs', 'User', {
			lockReason: 'TenantMismatch' as RolePlacementLockReason
		});
		const inherited = place('SameAs', 'User', {
			lockReason: 'toString' as RolePlacementLockReason
		});
		const missing = place('SameAs', 'User', { canPlace: false });

		expect(getPlacementLockLabel(unknown)).toBe('Locked');
		expect(getPlacementLockLabel(inherited)).toBe('Locked');
		expect(getPlacementLockLabel(missing)).toBe('Locked');
	});
});

describe('getPlacementRows', () => {
	it('collapses the leading places at or above the caller into one row naming their levels', () => {
		const rows = getPlacementRows(OPTIONS, ROLES, AUDITOR);

		expect(rows[0]).toEqual({ kind: 'aboveYou', names: ['Admin', 'BillingAdmin', 'RoleManager'] });
		expect(rows.slice(1).map((row) => (row.kind === 'option' ? row.index : -1))).toEqual([
			6, 7, 8, 9, 10, 11
		]);
	});

	it('keeps a single leading locked place as its own row', () => {
		const rows = getPlacementRows(OPTIONS.slice(5), ROLES, AUDITOR);

		expect(rows.every((row) => row.kind === 'option')).toBe(true);
		expect(rows).toHaveLength(7);
	});

	it('keeps every row when no place is above the caller', () => {
		expect(getPlacementRows(OPTIONS.slice(7), ROLES, AUDITOR)).toHaveLength(5);
	});
});

describe('needsVerifiedHoldersHint', () => {
	it('is true only when a place is locked for unverified holders', () => {
		expect(needsVerifiedHoldersHint(OPTIONS)).toBe(true);
		expect(needsVerifiedHoldersHint(OPTIONS.slice(7))).toBe(false);
	});
});

describe('getPlacementPreview', () => {
	it('describes joining a level and whose users the role will outrank', () => {
		expect(getPlacementPreview(option(7), ROLES, AUDITOR)).toEqual({
			position: 'Auditor joins Helpdesk and Support: no role on a level outranks another.',
			outranks: 'Its users will outrank users whose highest role is User or ReportsBot.',
			respacing: undefined
		});
	});

	it('previews the first custom level between the operator and No authority', () => {
		const roles = [
			makeRole('Superuser', 300, { isSystem: true }),
			makeRole('Auditor', 0),
			makeRole('Legacy', 150, { scope: 'Tenant' })
		];
		expect(getPlacementPreview(place('Below', 'Superuser'), roles, AUDITOR)).toMatchObject({
			position: 'Auditor sits below Superuser and above No authority.',
			outranks: undefined
		});
	});

	it('describes a new level between two levels', () => {
		const open = { ...option(6), canPlace: true, lockReason: null };
		expect(getPlacementPreview(open, ROLES, AUDITOR).position).toBe(
			'Auditor sits below RoleManager and above Helpdesk and Support.'
		);
	});

	it('names No authority under the lowest level and counts the roles that shift', () => {
		expect(getPlacementPreview(option(10), ROLES, AUDITOR)).toEqual({
			position: 'Auditor sits below User and above No authority.',
			outranks: 'Its users will outrank users whose highest role is ReportsBot.',
			respacing: '2 other roles shift to make room; the order of roles does not change.'
		});
		const one = { ...option(10), respacedRoleCount: 1 };
		expect(getPlacementPreview(one, ROLES, AUDITOR).respacing).toBe(
			'1 other role shifts to make room; the order of roles does not change.'
		);
	});

	it('includes the anchor level among the outranked roles of a new level above it', () => {
		const above = place('Above', 'User');
		expect(getPlacementPreview(above, ROLES, AUDITOR)).toMatchObject({
			position: 'Auditor sits below Helpdesk and Support and above User.',
			outranks: 'Its users will outrank users whose highest role is User or ReportsBot.'
		});
	});

	it('places the top custom level below the system role', () => {
		const top = place('Above', 'Admin');
		expect(getPlacementPreview(top, ROLES, AUDITOR).position).toBe(
			'Auditor sits below Superuser and above Admin.'
		);
	});

	it('names the first roles it outranks and counts the rest', () => {
		const top = place('Above', 'Admin');
		expect(getPlacementPreview(top, ROLES, AUDITOR).outranks).toBe(
			'Its users will outrank users whose highest role is Admin, BillingAdmin, RoleManager +4 more.'
		);
	});

	it('describes No authority without outranking anyone', () => {
		expect(getPlacementPreview(option(11), ROLES, AUDITOR)).toEqual({
			position: 'Auditor moves to No authority: it keeps its permissions but outranks no one.',
			respacing: undefined
		});
	});

	it('speaks Czech', () => {
		overwriteGetLocale(() => 'cs');
		expect(getPlacementPreview(option(10), ROLES, AUDITOR).respacing).toBe(
			'2 další role se posunou, aby vzniklo místo; pořadí rolí se nemění.'
		);
	});
});
