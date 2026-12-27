import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import type {
	AssignableRole,
	AssignedRole,
	RoleAssignmentLockReason,
	UserHierarchyRelation,
	UserRoleAssignment
} from '#lib/types';
import {
	getAssignableRoleText,
	getCurrentRoleLockText,
	getRankRelationCopy,
	hasAssignableRole,
	isCallerOutranking,
	needsAssignRolesNote,
	splitAssignableRoles
} from './role-assignment';

/** Creates a role assignment: a rank 200 caller who outranks a rank 120 user, unless overridden. */
function makeAssignment(overrides: Partial<UserRoleAssignment> = {}): UserRoleAssignment {
	return {
		relation: 'CallerOutranks',
		callerRank: 200,
		targetRank: 120,
		callerHighestRoles: [{ id: 'id-Admin', name: 'Admin' }],
		targetHighestRoles: [{ id: 'id-Compliance', name: 'Compliance Reviewer' }],
		canManage: true,
		canAssignRoles: true,
		canManageTwoFactor: true,
		canViewAuditTrail: true,
		currentRoles: [],
		assignableRoles: [],
		...overrides
	};
}

/** Creates a role the user does not hold: an assignable custom platform role unless overridden. */
function makeAssignable(
	name: string,
	rank: number,
	overrides: Partial<AssignableRole> = {}
): AssignableRole {
	return {
		id: `id-${name}`,
		name,
		rank,
		scope: 'Platform',
		isSystem: false,
		canAssign: true,
		lockReason: null,
		missingPermissions: [],
		...overrides
	};
}

/** Creates a role the user holds, locked with the given reason. */
function makeAssigned(lockReason: AssignedRole['lockReason']): AssignedRole {
	return {
		id: 'id-User',
		name: 'User',
		rank: 100,
		scope: 'Platform',
		isSystem: true,
		canRemove: false,
		lockReason
	};
}

const originalGetLocale = getLocale;

beforeEach(() => {
	overwriteGetLocale(() => 'en');
});

afterEach(() => {
	overwriteGetLocale(originalGetLocale);
});

describe('isCallerOutranking', () => {
	it('is true only for CallerOutranks', () => {
		expect(isCallerOutranking('CallerOutranks')).toBe(true);
		expect(isCallerOutranking('SameRank')).toBe(false);
		expect(isCallerOutranking('TargetOutranks')).toBe(false);
		expect(isCallerOutranking('Self')).toBe(false);
	});

	it('reads an unknown relation as not outranking', () => {
		expect(isCallerOutranking('Delegated' as UserHierarchyRelation)).toBe(false);
	});
});

describe('getRankRelationCopy', () => {
	/** Two roles tied at one rank, for either side. */
	const TIED = [
		{ id: 'id-Admin', name: 'Admin' },
		{ id: 'id-Ops', name: 'Ops' }
	];

	it('names both highest roles when the caller outranks the user', () => {
		const copy = getRankRelationCopy(makeAssignment());

		expect(copy.tone).toBe('outranks');
		expect(copy.title).toBe('You outrank this user');
		expect(copy.body).toBe(
			'Your highest role, Admin, is above their highest role, Compliance Reviewer.'
		);
		expect(copy.noPermissions).toBe(false);
	});

	it('ignores historical role references in the level descriptions', () => {
		const original = makeAssignment();
		const legacy = { ...makeAssigned(null), scope: 'Tenant' as const };
		const other = makeAssignable('Historical', 200, { scope: 'Tenant' });
		const assignment = makeAssignment({
			currentRoles: [legacy],
			assignableRoles: [other],
			targetHighestRoles: [legacy, ...original.targetHighestRoles],
			callerHighestRoles: [other, ...original.callerHighestRoles]
		});
		expect(getRankRelationCopy(assignment)).toEqual(getRankRelationCopy(original));
	});

	it('words tied highest roles in the plural', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				callerHighestRoles: TIED,
				targetHighestRoles: [
					{ id: 'id-A', name: 'Auditor' },
					{ id: 'id-B', name: 'Billing' }
				]
			})
		);

		expect(copy.body).toBe(
			'Your highest roles, Admin and Ops, are above their highest roles, Auditor and Billing.'
		);
	});

	it('names the caller roles from the read model, not from any other role list', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				callerHighestRoles: [{ id: 'id-Support', name: 'Support' }],
				assignableRoles: [makeAssignable('Admin', 200)]
			})
		);

		expect(copy.body).toBe(
			'Your highest role, Support, is above their highest role, Compliance Reviewer.'
		);
	});

	it('shows only the title when the caller outranks the user but no caller role is named', () => {
		const copy = getRankRelationCopy(makeAssignment({ callerHighestRoles: [] }));

		expect(copy.tone).toBe('outranks');
		expect(copy.title).toBe('You outrank this user');
		expect(copy.body).toBeUndefined();
	});

	it('covers an outranked user without roles', () => {
		const copy = getRankRelationCopy(makeAssignment({ targetRank: 0, targetHighestRoles: [] }));

		expect(copy.body).toBe('They hold no roles, so they are below your level.');
	});

	it('flags an outranking caller that the server grants no action', () => {
		const copy = getRankRelationCopy(
			makeAssignment({ canManage: false, canAssignRoles: false, canManageTwoFactor: false })
		);

		expect(copy.tone).toBe('outranks');
		expect(copy.noPermissions).toBe(true);
	});

	it('does not flag a caller that can still act on the account', () => {
		const copy = getRankRelationCopy(
			makeAssignment({ canManage: false, canAssignRoles: false, canManageTwoFactor: true })
		);

		expect(copy.noPermissions).toBe(false);
	});

	it('locks a user on the caller level and joins tied highest roles', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				relation: 'SameRank',
				targetRank: 200,
				targetHighestRoles: TIED,
				canManage: false,
				canAssignRoles: false,
				canManageTwoFactor: false
			})
		);

		expect(copy.tone).toBe('locked');
		expect(copy.title).toBe('You cannot manage this user');
		expect(copy.body).toBe(
			'Their highest roles, Admin and Ops, are on your level. Only someone above you both can change their roles or account.'
		);
		expect(copy.noPermissions).toBe(false);
	});

	it('locks a single highest role on the caller level', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				relation: 'SameRank',
				targetHighestRoles: [{ id: 'id-Admin', name: 'Admin' }]
			})
		);

		expect(copy.body).toBe(
			'Their highest role, Admin, is on your level. Only someone above you both can change their roles or account.'
		);
	});

	it('explains the same level without naming a role when both sides hold none (fail-closed)', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				relation: 'SameRank',
				callerRank: 0,
				targetRank: 0,
				callerHighestRoles: [],
				targetHighestRoles: []
			})
		);

		expect(copy.body).toBe(
			'You are on the same level, so neither of you has authority over the other. Only someone above you both can change their roles or account.'
		);
	});

	it('names both highest roles of a user who outranks the caller', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				relation: 'TargetOutranks',
				targetRank: 300,
				targetHighestRoles: [{ id: 'id-Superuser', name: 'Superuser' }]
			})
		);

		expect(copy.tone).toBe('locked');
		expect(copy.body).toBe('Their highest role, Superuser, is above your highest role, Admin.');
	});

	it('words tied roles on either side of a user who outranks the caller', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				relation: 'TargetOutranks',
				targetRank: 300,
				callerHighestRoles: TIED,
				targetHighestRoles: [
					{ id: 'id-Root', name: 'Root' },
					{ id: 'id-Superuser', name: 'Superuser' }
				]
			})
		);

		expect(copy.body).toBe(
			'Their highest roles, Root and Superuser, are above your highest roles, Admin and Ops.'
		);
	});

	it('says only that the user is above the caller when no caller role is named (fail-closed)', () => {
		const copy = getRankRelationCopy(
			makeAssignment({
				relation: 'TargetOutranks',
				callerRank: 0,
				targetRank: 300,
				callerHighestRoles: [],
				targetHighestRoles: [{ id: 'id-Superuser', name: 'Superuser' }]
			})
		);

		expect(copy.tone).toBe('locked');
		expect(copy.body).toBe('This user is above your level.');
	});

	it('words a user above the caller with no highest roles reported', () => {
		const copy = getRankRelationCopy(
			makeAssignment({ relation: 'TargetOutranks', targetRank: 300, targetHighestRoles: [] })
		);

		expect(copy.body).toBe('This user is above your level.');
	});

	it('locks the caller own account', () => {
		const copy = getRankRelationCopy(makeAssignment({ relation: 'Self' }));

		expect(copy.tone).toBe('locked');
		// Not "You cannot manage this user": the account is the caller's own.
		expect(copy.title).toBe('You cannot change your own roles');
		expect(copy.body).toBe(
			'This is your own account. Someone above your level has to change your roles.'
		);
	});

	it('locks an unknown relation without a body', () => {
		const copy = getRankRelationCopy(
			makeAssignment({ relation: 'Delegated' as UserHierarchyRelation })
		);

		expect(copy.tone).toBe('locked');
		expect(copy.title).toBe('You cannot manage this user');
		expect(copy.body).toBeUndefined();
	});

	it.each(['en', 'cs'] as const)('resolves every variant without a rank number (%s)', (locale) => {
		overwriteGetLocale(() => locale);
		const relations: UserHierarchyRelation[] = ['CallerOutranks', 'SameRank', 'TargetOutranks'];
		const sides = [[], [{ id: 'id-Auditor', name: 'Auditor' }], TIED];
		for (const relation of relations) {
			for (const targetHighestRoles of sides) {
				for (const callerHighestRoles of [[], [{ id: 'id-Admin', name: 'Admin' }], TIED]) {
					const copy = getRankRelationCopy(
						makeAssignment({ relation, targetHighestRoles, callerHighestRoles })
					);
					const text = `${copy.title} ${copy.body ?? ''}`;
					// Only an outranking caller with no named role and a user with roles is title-only.
					const titleOnly =
						relation === 'CallerOutranks' &&
						callerHighestRoles.length === 0 &&
						targetHighestRoles.length > 0;
					if (titleOnly) expect(copy.body).toBeUndefined();
					else expect(copy.body).toBeDefined();
					// An unmatched variant renders the message key; a missed input leaves its braces.
					expect(text).not.toContain('admin_');
					expect(text).not.toMatch(/[{}\d]/);
				}
			}
		}
	});

	it('uses Czech copy in the Czech locale', () => {
		overwriteGetLocale(() => 'cs');
		const copy = getRankRelationCopy(makeAssignment());

		expect(copy.title).toBe('Máte vyšší úroveň než tento uživatel');
		expect(copy.body).toBe(
			'Vaše nejvyšší role, Admin, je nad nejvyšší rolí tohoto uživatele, Compliance Reviewer.'
		);
	});

	it('words tied roles in Czech with a conjunction list', () => {
		overwriteGetLocale(() => 'cs');
		const copy = getRankRelationCopy(
			makeAssignment({ relation: 'SameRank', targetHighestRoles: TIED })
		);

		// Intl.ListFormat may bind the Czech conjunction with a non-breaking space.
		expect(copy.body?.replace(/\s/g, ' ')).toBe(
			'Nejvyšší role tohoto uživatele, Admin a Ops, jsou na vaší úrovni. Role a účet tohoto uživatele může měnit jen někdo nad vámi oběma.'
		);
	});
});

describe('getAssignableRoleText', () => {
	it('says Can assign for an assignable role', () => {
		expect(getAssignableRoleText(makeAssignable('Support', 150))).toBe('Can assign');
	});

	it.each<[RoleAssignmentLockReason, string]>([
		['RankAboveCaller', 'Above you'],
		['RankEqualsCaller', 'Your level'],
		['EmailNotVerified', 'Needs a verified email'],
		['AssignRolesNotHeld', 'Changing roles requires platform.users.assign_roles'],
		['SelfAssignment', 'You cannot change your own roles'],
		['TargetNotOutranked', 'This user is not below your level']
	])('explains %s', (lockReason, text) => {
		expect(
			getAssignableRoleText(makeAssignable('Role', 100, { canAssign: false, lockReason }))
		).toBe(text);
	});

	it('names the missing permissions, capped at two', () => {
		const role = makeAssignable('Auditor', 50, {
			canAssign: false,
			lockReason: 'PermissionsNotHeld',
			missingPermissions: ['platform.users.view_pii', 'jobs.manage', 'platform.roles.manage']
		});

		expect(getAssignableRoleText(role)).toBe(
			'Grants platform.users.view_pii, jobs.manage +1 more, which you do not hold'
		);
	});

	it('uses the generic copy when the missing permissions are not listed', () => {
		const role = makeAssignable('Auditor', 50, {
			canAssign: false,
			lockReason: 'PermissionsNotHeld',
			missingPermissions: []
		});

		expect(getAssignableRoleText(role)).toBe('Grants permissions you do not hold');
	});

	it('reads an unknown or missing reason as Locked', () => {
		expect(
			getAssignableRoleText(
				makeAssignable('Role', 100, {
					canAssign: false,
					lockReason: 'QuotaReached' as RoleAssignmentLockReason
				})
			)
		).toBe('Locked');
		expect(
			getAssignableRoleText(makeAssignable('Role', 100, { canAssign: false, lockReason: null }))
		).toBe('Locked');
	});
});

describe('getCurrentRoleLockText', () => {
	it('explains why a held role cannot be removed', () => {
		expect(getCurrentRoleLockText(makeAssigned('RankEqualsCaller'))).toBe('Your level');
		expect(getCurrentRoleLockText(makeAssigned('PermissionsNotHeld'))).toBe(
			getAssignableRoleText(
				makeAssignable('Role', 100, { canAssign: false, lockReason: 'PermissionsNotHeld' })
			)
		);
	});

	it.each(['AssignRolesNotHeld', 'SelfAssignment', 'TargetNotOutranked'] as const)(
		'gives no row text for the account-level reason %s, stated once outside the rows',
		(reason) => {
			expect(getCurrentRoleLockText(makeAssigned(reason))).toBeUndefined();
		}
	);

	it('gives no text for an unknown or missing reason', () => {
		expect(
			getCurrentRoleLockText(makeAssigned('QuotaReached' as RoleAssignmentLockReason))
		).toBeUndefined();
		expect(getCurrentRoleLockText(makeAssigned(null))).toBeUndefined();
	});
});

describe('splitAssignableRoles', () => {
	const SUPERUSER = makeAssignable('Superuser', 300, {
		canAssign: false,
		lockReason: 'RankAboveCaller'
	});
	const ADMIN = makeAssignable('Admin', 200, { canAssign: false, lockReason: 'RankEqualsCaller' });
	const SUPPORT = makeAssignable('Support', 150);
	const DRAFT = makeAssignable('Draft', 0, { canAssign: false, lockReason: 'PermissionsNotHeld' });

	it('puts roles at or above the caller rank before the divider, in the server order', () => {
		const groups = splitAssignableRoles([SUPERUSER, ADMIN, SUPPORT, DRAFT], 200);

		expect(groups.atOrAbove).toEqual([SUPERUSER, ADMIN]);
		expect(groups.below).toEqual([SUPPORT, DRAFT]);
	});

	it('places by rank only, never changing whether a role can be assigned', () => {
		const lockedBelow = makeAssignable('Ops', 100, {
			canAssign: false,
			lockReason: 'EmailNotVerified'
		});
		const groups = splitAssignableRoles([lockedBelow], 200);

		expect(groups.below).toEqual([lockedBelow]);
		expect(groups.below[0]?.canAssign).toBe(false);
	});

	it('puts every role before the divider for a rank 0 caller', () => {
		const groups = splitAssignableRoles([SUPPORT, DRAFT], 0);

		expect(groups.atOrAbove).toEqual([SUPPORT, DRAFT]);
		expect(groups.below).toEqual([]);
	});
});

describe('hasAssignableRole', () => {
	it('is true when any role can be assigned', () => {
		expect(
			hasAssignableRole([
				makeAssignable('Admin', 200, { canAssign: false }),
				makeAssignable('Support', 150)
			])
		).toBe(true);
	});

	it('is false for an empty list or only locked roles', () => {
		expect(hasAssignableRole([])).toBe(false);
		expect(hasAssignableRole([makeAssignable('Admin', 200, { canAssign: false })])).toBe(false);
	});
});

describe('needsAssignRolesNote', () => {
	it('is true when the caller outranks the user and may act on the account but not its roles', () => {
		expect(needsAssignRolesNote(makeAssignment({ canAssignRoles: false }))).toBe(true);
		expect(
			needsAssignRolesNote(
				makeAssignment({ canAssignRoles: false, canManage: false, canManageTwoFactor: true })
			)
		).toBe(true);
	});

	it('is false when the caller can assign roles', () => {
		expect(needsAssignRolesNote(makeAssignment())).toBe(false);
	});

	it('is false when no action is granted, since the banner notice already explains it', () => {
		expect(
			needsAssignRolesNote(
				makeAssignment({ canAssignRoles: false, canManage: false, canManageTwoFactor: false })
			)
		).toBe(false);
	});

	it('is false when the caller does not outrank the user, since the locked banner explains it', () => {
		for (const relation of ['SameRank', 'TargetOutranks', 'Self'] as const) {
			expect(
				needsAssignRolesNote(makeAssignment({ relation, canAssignRoles: false, canManage: false }))
			).toBe(false);
		}
	});
});
