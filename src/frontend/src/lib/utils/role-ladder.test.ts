import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { getLocale, overwriteGetLocale } from '$lib/paraglide/runtime';
import type { AdminRole, CallerRoleAuthority, RoleLockReason } from '$lib/types';
import {
	canMoveRole,
	getCallerPinRank,
	getRoleDetailStatus,
	ROLE_STATUS_BADGE_VARIANTS,
	getRoleLadderLevels,
	getRoleStatus,
	getRoleStatusLabel,
	getRoleStatusText,
	getYouAreHerePlacement,
	groupPermissions,
	groupRolesIntoLevels,
	isCallerRankRole,
	showsFixedLevelHint
} from './role-ladder';

/** Creates a role as the roles list returns it: a locked custom tenant role unless overridden. */
function makeRole(name: string, rank: number, overrides: Partial<AdminRole> = {}): AdminRole {
	return {
		id: `id-${name}`,
		name,
		rank,
		isSystem: false,
		scope: 'Tenant',
		userCount: 0,
		permissions: [],
		grantsAllPermissions: false,
		canManage: false,
		canEditDescription: false,
		heldByCaller: false,
		lockReason: 'RankAboveCaller',
		missingPermissions: [],
		...overrides
	};
}

/** Creates a caller authority: a rank 200 caller who can manage roles unless overridden. */
function makeAuthority(overrides: Partial<CallerRoleAuthority> = {}): CallerRoleAuthority {
	return {
		rank: 200,
		highestRoles: [{ id: 'id-Admin', name: 'Admin' }],
		canManageRoles: true,
		tenantRankCeiling: 300,
		...overrides
	};
}

const SUPERUSER = makeRole('Superuser', 300, { isSystem: true, scope: 'Platform' });
const ADMIN = makeRole('Admin', 200, { isSystem: true, lockReason: 'RankEqualsCaller' });
const SUPPORT = makeRole('Support', 150, { canManage: true, lockReason: null });
const USER = makeRole('User', 100, { isSystem: true, canManage: true, lockReason: null });
const DRAFT = makeRole('Draft', 0, { canManage: true, lockReason: null });

/** The roles list in the server's order. */
const ROLES = [SUPERUSER, ADMIN, SUPPORT, USER, DRAFT];

const originalGetLocale = getLocale;

beforeEach(() => {
	overwriteGetLocale(() => 'en');
});

afterEach(() => {
	overwriteGetLocale(originalGetLocale);
});

describe('groupPermissions', () => {
	it('groups by category in first-seen order and reads underscores as spaces', () => {
		expect(groupPermissions(['users.view', 'roles.view', 'users.assign_roles'])).toEqual([
			{ category: 'users', actions: ['view', 'assign roles'] },
			{ category: 'roles', actions: ['view'] }
		]);
	});

	it('keeps a value without a dot as its own category', () => {
		expect(groupPermissions(['audit'])).toEqual([{ category: 'audit', actions: ['audit'] }]);
	});

	it('returns no groups for no permissions', () => {
		expect(groupPermissions([])).toEqual([]);
	});
});

describe('getRoleStatus', () => {
	it('follows the server canManage flag', () => {
		expect(getRoleStatus(SUPPORT)).toBe('canManage');
	});

	it('is view only when the caller only lacks roles.manage', () => {
		expect(getRoleStatus(makeRole('User', 100, { lockReason: 'RolesManageNotHeld' }))).toBe(
			'viewOnly'
		);
	});

	it.each<RoleLockReason>(['RankAboveCaller', 'RankEqualsCaller', 'PermissionsNotHeld'])(
		'is locked for %s',
		(lockReason) => {
			expect(getRoleStatus(makeRole('Role', 100, { lockReason }))).toBe('locked');
		}
	);

	it('is locked for a lock reason this client does not know', () => {
		const role = makeRole('Role', 100, { lockReason: 'TenantMismatch' as RoleLockReason });
		expect(getRoleStatus(role)).toBe('locked');
	});

	it('names each status', () => {
		expect(getRoleStatusText('canManage')).toBe('Can change');
		expect(getRoleStatusText('viewOnly')).toBe('View only');
		expect(getRoleStatusText('locked')).toBe('Locked');
	});
});

describe('getRoleStatusLabel', () => {
	it('needs no explanation for a manageable custom role', () => {
		expect(getRoleStatusLabel(SUPPORT)).toBeUndefined();
	});

	it('says a manageable system role allows permission changes only', () => {
		expect(getRoleStatusLabel(USER)).toBe('Permissions only - system role');
	});

	it('says a held role is description only when the caller may describe it', () => {
		const held = makeRole('Admin', 200, {
			heldByCaller: true,
			canEditDescription: true,
			lockReason: 'RankEqualsCaller'
		});
		expect(getRoleStatusLabel(held)).toBe('Your level - description only');
	});

	it('falls back to the lock reason for a held role the caller may not describe', () => {
		const held = makeRole('Admin', 200, { heldByCaller: true, lockReason: 'RankEqualsCaller' });
		expect(getRoleStatusLabel(held)).toBe('Your level');
	});

	it('explains a role ranked above the caller', () => {
		expect(getRoleStatusLabel(SUPERUSER)).toBe('Above you');
	});

	it('explains a role at the caller rank', () => {
		expect(getRoleStatusLabel(ADMIN)).toBe('Your level');
	});

	it('names a single missing permission', () => {
		const role = makeRole('Compliance', 120, {
			lockReason: 'PermissionsNotHeld',
			missingPermissions: ['users.view_pii']
		});
		expect(getRoleStatusLabel(role)).toBe('Grants users.view_pii, which you do not hold');
	});

	it('names two missing permissions as a list in the app language', () => {
		const role = makeRole('Compliance', 120, {
			lockReason: 'PermissionsNotHeld',
			missingPermissions: ['users.view_pii', 'jobs.manage']
		});
		expect(getRoleStatusLabel(role)).toBe(
			'Grants users.view_pii and jobs.manage, which you do not hold'
		);

		// Czech keeps the one-letter conjunction on the line with a no-break space.
		overwriteGetLocale(() => 'cs');
		expect(getRoleStatusLabel(role)?.replaceAll('\u00a0', ' ')).toBe(
			'Uděluje users.view_pii a jobs.manage, které nemáte'
		);
	});

	it('names the first two missing permissions and counts the rest', () => {
		const role = makeRole('Compliance', 120, {
			lockReason: 'PermissionsNotHeld',
			missingPermissions: ['a.one', 'b.two', 'c.three', 'd.four']
		});
		expect(getRoleStatusLabel(role)).toBe('Grants a.one, b.two +2 more, which you do not hold');

		overwriteGetLocale(() => 'cs');
		expect(getRoleStatusLabel(role)).toBe('Uděluje a.one, b.two a 2 další, které nemáte');
	});

	it('uses the generic copy when the role grants every permission', () => {
		const role = makeRole('Operator', 120, { lockReason: 'PermissionsNotHeld' });
		expect(getRoleStatusLabel(role)).toBe('Grants permissions you do not hold');
	});

	it('explains a missing roles.manage', () => {
		const role = makeRole('User', 100, { lockReason: 'RolesManageNotHeld' });
		expect(getRoleStatusLabel(role)).toBe('Changing roles requires roles.manage');
	});

	it('adds no line for an unknown or missing lock reason, as the Locked pill says it all', () => {
		const unknown = makeRole('Role', 100, { lockReason: 'TenantMismatch' as RoleLockReason });
		expect(getRoleStatusLabel(unknown)).toBeUndefined();
		expect(getRoleStatusLabel(makeRole('Role', 100, { lockReason: null }))).toBeUndefined();
	});

	it('does not read an inherited property name as a lock reason', () => {
		const role = makeRole('Role', 100, { lockReason: 'toString' as RoleLockReason });
		expect(getRoleStatusLabel(role)).toBeUndefined();
	});
});

describe('groupRolesIntoLevels', () => {
	it('groups equal ranks into one level, highest first, keeping the list order inside', () => {
		const auditor = makeRole('Auditor', 150);
		expect(groupRolesIntoLevels([ADMIN, auditor, SUPPORT, USER])).toEqual([
			[ADMIN],
			[auditor, SUPPORT],
			[USER]
		]);
	});

	it('orders the levels by rank even when the list is not', () => {
		expect(groupRolesIntoLevels([USER, ADMIN])).toEqual([[ADMIN], [USER]]);
	});

	it('reads a missing rank as 0', () => {
		const role = makeRole('Legacy', 0, { rank: undefined });
		expect(groupRolesIntoLevels([role, DRAFT])).toEqual([[role, DRAFT]]);
	});
});

describe('getRoleLadderLevels', () => {
	it('splits platform levels, tenant levels and the No authority roles', () => {
		expect(getRoleLadderLevels(ROLES)).toEqual({
			platform: [[SUPERUSER]],
			tenant: [[ADMIN], [SUPPORT], [USER]],
			noAuthority: [DRAFT]
		});
	});

	it('reads a missing scope as tenant', () => {
		const role = makeRole('Legacy', 10, { scope: undefined });
		expect(getRoleLadderLevels([role])).toEqual({
			platform: [],
			tenant: [[role]],
			noAuthority: []
		});
	});

	it('keeps an empty No authority level', () => {
		expect(getRoleLadderLevels([ADMIN]).noAuthority).toEqual([]);
	});
});

describe('getYouAreHerePlacement', () => {
	const levels = getRoleLadderLevels(ROLES);

	it('sits below the caller level of the tenant section', () => {
		expect(getYouAreHerePlacement(levels, 200)).toEqual({ section: 'tenant', index: 1 });
	});

	it('never splits a tie: the whole caller level stays above the marker', () => {
		const tied = getRoleLadderLevels([SUPERUSER, ADMIN, makeRole('Auditor', 200), SUPPORT, USER]);
		expect(tied.tenant[0]).toHaveLength(2);
		expect(getYouAreHerePlacement(tied, 200)).toEqual({ section: 'tenant', index: 1 });
	});

	it('sits in the platform section, below the operator level, for an operator', () => {
		expect(getYouAreHerePlacement(levels, 300)).toEqual({ section: 'platform', index: 1 });
	});

	it('sits at the top of the tenant section for a caller between the scopes', () => {
		expect(getYouAreHerePlacement(levels, 250)).toEqual({ section: 'tenant', index: 0 });
	});

	it('sits after the No authority level for a caller without authority', () => {
		expect(getYouAreHerePlacement(levels, 0)).toEqual({ section: 'noAuthority' });
	});

	it('uses the tenant section when there are no platform roles', () => {
		const tenantOnly = getRoleLadderLevels([ADMIN, USER]);
		expect(getYouAreHerePlacement(tenantOnly, 200)).toEqual({ section: 'tenant', index: 1 });
	});
});

describe('getCallerPinRank', () => {
	const heldAdmin = { ...ADMIN, heldByCaller: true };
	const heldUser = { ...USER, heldByCaller: true };

	it('uses the caller authority rank when it loaded', () => {
		expect(getCallerPinRank([heldAdmin, heldUser], makeAuthority({ rank: 150 }))).toBe(150);
	});

	it('reads a missing authority rank as 0', () => {
		expect(getCallerPinRank([heldUser], makeAuthority({ rank: undefined }))).toBe(0);
	});

	it('falls back to the highest held rank when the authority did not load', () => {
		expect(getCallerPinRank([SUPERUSER, heldAdmin, SUPPORT, heldUser], null)).toBe(200);
	});

	it('pins nothing without the authority and without held roles', () => {
		expect(getCallerPinRank(ROLES, null)).toBeUndefined();
	});
});

describe('isCallerRankRole', () => {
	it('pins a held role at the pin rank', () => {
		expect(isCallerRankRole({ ...ADMIN, heldByCaller: true }, 200)).toBe(true);
	});

	it('does not pin a held role below the pin rank', () => {
		expect(isCallerRankRole({ ...USER, heldByCaller: true }, 200)).toBe(false);
	});

	it('does not pin a role at the pin rank the caller does not hold', () => {
		expect(isCallerRankRole(ADMIN, 200)).toBe(false);
	});

	it('pins nothing without a pin rank', () => {
		expect(isCallerRankRole({ ...ADMIN, heldByCaller: true }, undefined)).toBe(false);
	});
});

describe('canMoveRole', () => {
	it('moves a custom tenant role the caller can manage', () => {
		expect(canMoveRole(SUPPORT)).toBe(true);
		expect(canMoveRole(DRAFT)).toBe(true);
	});

	it('never moves a system role, even a manageable one', () => {
		expect(canMoveRole(USER)).toBe(false);
	});

	it('never moves a platform role or a role the caller cannot manage', () => {
		expect(canMoveRole({ ...SUPPORT, scope: 'Platform' })).toBe(false);
		expect(canMoveRole({ ...SUPPORT, canManage: false })).toBe(false);
	});
});

describe('showsFixedLevelHint', () => {
	it('shows on a built-in tenant role below the caller', () => {
		expect(showsFixedLevelHint(USER)).toBe(true);
		expect(
			showsFixedLevelHint({ ...USER, canManage: false, lockReason: 'PermissionsNotHeld' })
		).toBe(true);
	});

	it('hides on a built-in role on the caller level or above, whose level no move can join', () => {
		expect(showsFixedLevelHint(ADMIN)).toBe(false);
		expect(showsFixedLevelHint({ ...ADMIN, lockReason: 'RankAboveCaller' })).toBe(false);
	});

	it('hides on platform and custom roles', () => {
		expect(showsFixedLevelHint(SUPERUSER)).toBe(false);
		expect(showsFixedLevelHint(SUPPORT)).toBe(false);
	});
});

describe('getRoleDetailStatus', () => {
	it('is view only without roles.manage in the session, whatever the server flags say', () => {
		expect(getRoleDetailStatus(USER, false)).toEqual({
			status: 'viewOnly',
			text: 'View only',
			reason: 'Changing roles requires roles.manage'
		});
	});

	it('is view only when the server says roles.manage is not held', () => {
		const role = makeRole('User', 100, { lockReason: 'RolesManageNotHeld' });
		expect(getRoleDetailStatus(role, true)).toEqual({
			status: 'viewOnly',
			text: 'View only',
			reason: 'Changing roles requires roles.manage'
		});
	});

	it('matches the roles page pill and reason for a manageable role', () => {
		expect(getRoleDetailStatus(SUPPORT, true)).toEqual({
			status: 'canManage',
			text: 'Can change',
			reason: undefined
		});
		expect(getRoleDetailStatus(USER, true)).toEqual({
			status: 'canManage',
			text: 'Can change',
			reason: getRoleStatusLabel(USER)
		});
	});

	it('shows a locked role as Locked with its reason in levels, never a rank', () => {
		expect(getRoleDetailStatus(SUPERUSER, true)).toEqual({
			status: 'locked',
			text: 'Locked',
			reason: 'Above you'
		});
		expect(getRoleDetailStatus(ADMIN, true).reason).toBe('Your level');
		const held = makeRole('Admin', 200, {
			heldByCaller: true,
			canEditDescription: true,
			lockReason: 'RankEqualsCaller'
		});
		expect(getRoleDetailStatus(held, true).reason).toBe('Your level - description only');
	});

	it('gives an unknown or missing lock reason no reason line', () => {
		const newer = makeRole('Newer', 120, { lockReason: 'SomethingNewer' as RoleLockReason });
		expect(getRoleDetailStatus(newer, true)).toEqual({
			status: 'locked',
			text: 'Locked',
			reason: undefined
		});
		expect(getRoleDetailStatus(undefined, true)).toEqual({
			status: 'locked',
			text: 'Locked',
			reason: undefined
		});
	});
});

describe('ROLE_STATUS_BADGE_VARIANTS', () => {
	it('styles each status the same way on the roles page and role detail', () => {
		expect(ROLE_STATUS_BADGE_VARIANTS).toEqual({
			canManage: 'successSoft',
			viewOnly: 'secondary',
			locked: 'outline'
		});
	});
});
