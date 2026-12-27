import { describe, expect, it } from 'vitest';
import type { AdminRole, RolePlacementOption } from '#lib/types';
import { getRoleDragScrollStep, getRoleDropTargets, isRoleDropPlace } from './role-drag';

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

// The seven ranked levels start at Superuser. Helpdesk and Support share level index 4.
// The draft ReportsBot sits at No authority.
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
const current = { lockReason: 'CurrentPosition' as const, isCurrent: true };

// The places of Auditor as the server lists them, top to bottom.
const OPTIONS: RolePlacementOption[] = [
	place('Above', 'Admin', aboveYou), // 0
	place('SameAs', 'Admin', aboveYou), // 1
	place('Below', 'Admin', aboveYou), // 2
	place('SameAs', 'BillingAdmin', aboveYou), // 3
	place('Below', 'BillingAdmin', aboveYou), // 4
	place('SameAs', 'RoleManager', aboveYou), // 5
	place('Below', 'RoleManager', { lockReason: 'HoldersNotVerified' }), // 6
	place('SameAs', 'Helpdesk'), // 7
	place('SameAs', null, current), // 8: its own level
	place('SameAs', 'User'), // 9
	place('Below', 'User'), // 10
	place('NoAuthority', null) // 11
];

/** The option indexes of a target map, by ladder position. */
function indexes(map: Map<number, { index: number }>): [number, number][] {
	return [...map].map(([position, target]) => [position, target.index]);
}

describe('isRoleDropPlace', () => {
	it('takes a drop only on an open place that is not the current one', () => {
		expect(isRoleDropPlace(place('SameAs', 'User'))).toBe(true);
		expect(isRoleDropPlace(place('SameAs', 'User', aboveYou))).toBe(false);
		expect(isRoleDropPlace(place('SameAs', 'User', { canPlace: true, isCurrent: true }))).toBe(
			false
		);
	});
});

describe('getRoleDropTargets', () => {
	it('maps open gaps, levels and No authority to their places on the ladder', () => {
		const targets = getRoleDropTargets(OPTIONS, ROLES);

		// Join Helpdesk/Support (level 4) and User (level 6).
		expect(indexes(targets.levels)).toEqual([
			[4, 7],
			[6, 9]
		]);
		// Below User: the line above No authority (after the 7 platform levels).
		expect(indexes(targets.gaps)).toEqual([[7, 10]]);
		expect(targets.noAuthority?.index).toBe(11);
	});

	it('shows no target for locked places, the current place or the own level', () => {
		const targets = getRoleDropTargets(OPTIONS, ROLES);
		const shown = [
			...targets.levels.values(),
			...targets.gaps.values(),
			...(targets.noAuthority ? [targets.noAuthority] : [])
		].map((target) => target.index);

		for (const hidden of [0, 1, 2, 3, 4, 5, 6, 8]) expect(shown).not.toContain(hidden);
	});

	it('puts Above a level on the line before it and Below a level on the line after it', () => {
		const targets = getRoleDropTargets(
			[place('Above', 'Admin'), place('Below', 'Helpdesk')],
			ROLES
		);

		expect(indexes(targets.gaps)).toEqual([
			[1, 0],
			[5, 1]
		]);
		expect(targets.levels.size).toBe(0);
	});

	it('finds the level of any role on it, not only the first', () => {
		const targets = getRoleDropTargets(
			[place('SameAs', 'Support'), place('Below', 'Support')],
			ROLES
		);

		expect(indexes(targets.levels)).toEqual([[4, 0]]);
		expect(indexes(targets.gaps)).toEqual([[5, 1]]);
	});

	it('puts both spellings of one gap on the same line, the first one listed winning', () => {
		const targets = getRoleDropTargets(
			[place('Below', 'BillingAdmin'), place('Above', 'RoleManager')],
			ROLES
		);

		expect(indexes(targets.gaps)).toEqual([[3, 0]]);
	});

	it('puts a gap above a role at rank 0 on the line above No authority', () => {
		const targets = getRoleDropTargets([place('Above', 'ReportsBot')], ROLES);

		expect(indexes(targets.gaps)).toEqual([[7, 0]]);
	});

	it('never shows a level or a line below No authority', () => {
		const targets = getRoleDropTargets(
			[place('SameAs', 'ReportsBot'), place('Below', 'ReportsBot')],
			ROLES
		);

		expect(targets.levels.size).toBe(0);
		expect(targets.gaps.size).toBe(0);
		expect(targets.noAuthority).toBeUndefined();
	});

	it('places the first custom role below the system operator when the server offers it', () => {
		const targets = getRoleDropTargets(
			[place('Below', 'Superuser')],
			[makeRole('Superuser', 300, { isSystem: true }), makeRole('Draft', 0)]
		);
		expect(indexes(targets.gaps)).toEqual([[1, 0]]);
	});

	it('shows nothing for an absent or historical anchor', () => {
		const targets = getRoleDropTargets(
			[place('SameAs', 'Gone'), place('Below', 'Gone'), place('Above', 'Legacy')],
			[...ROLES, makeRole('Legacy', 130, { scope: 'Tenant' })]
		);

		expect(targets.levels.size).toBe(0);
		expect(targets.gaps.size).toBe(0);
	});

	it('ignores a placement this client does not know', () => {
		const unknown = place('SameAs', 'User', {
			placement: 'Beside' as RolePlacementOption['placement']
		});

		const targets = getRoleDropTargets([unknown], ROLES);

		expect(targets.levels.size).toBe(0);
		expect(targets.gaps.size).toBe(0);
	});

	it('shows no target without places', () => {
		const targets = getRoleDropTargets([], ROLES);

		expect(targets.levels.size).toBe(0);
		expect(targets.gaps.size).toBe(0);
		expect(targets.noAuthority).toBeUndefined();
	});
});

describe('getRoleDragScrollStep', () => {
	// A visible area from 100 to 700 with 48px edges.
	const step = (y: number) => getRoleDragScrollStep(y, 100, 700, 16);

	it('does not scroll away from the edges', () => {
		expect(step(148)).toBe(0);
		expect(step(400)).toBe(0);
		expect(step(652)).toBe(0);
	});

	it('scrolls up near the top and down near the bottom, faster closer to the edge', () => {
		expect(step(147)).toBe(-1);
		expect(step(124)).toBe(-8);
		expect(step(100)).toBe(-16);
		expect(step(653)).toBe(1);
		expect(step(676)).toBe(8);
		expect(step(700)).toBe(16);
	});

	it('caps the step past the edge', () => {
		expect(step(20)).toBe(-16);
		expect(step(900)).toBe(16);
	});

	it('never scrolls an area too short for two edges', () => {
		expect(getRoleDragScrollStep(100, 100, 190, 16)).toBe(0);
	});
});
