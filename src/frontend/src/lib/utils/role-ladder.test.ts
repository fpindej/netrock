import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { getLocale, overwriteGetLocale } from '$lib/paraglide/runtime';
import type { AdminRole, CallerRoleAuthority, RoleLockReason } from '$lib/types';
import {
	formatBuiltInRoleRanks,
	getCallerPinRank,
	getHighestCustomRank,
	getManageCount,
	getNewRoleRankLimit,
	getRoleStatus,
	getRoleStatusLabel,
	getRoleStatusText,
	getYouAreHerePlacement,
	groupPermissions,
	isCallerRankRole,
	isRankWithinLimit,
	splitRolesByScope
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
		newRoleRankRange: { min: 0, max: 199, limitedByCeiling: false },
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
		expect(getRoleStatusText('canManage')).toBe('Can manage');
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
		expect(getRoleStatusLabel(held)).toBe('Your own rank - description only');
	});

	it('falls back to the lock reason for a held role the caller may not describe', () => {
		const held = makeRole('Admin', 200, { heldByCaller: true, lockReason: 'RankEqualsCaller' });
		expect(getRoleStatusLabel(held)).toBe('Same rank as you');
	});

	it('explains a role ranked above the caller', () => {
		expect(getRoleStatusLabel(SUPERUSER)).toBe('Ranks above you');
	});

	it('explains a role at the caller rank', () => {
		expect(getRoleStatusLabel(ADMIN)).toBe('Same rank as you');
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

describe('splitRolesByScope', () => {
	it('splits by scope and keeps the server order', () => {
		expect(splitRolesByScope(ROLES)).toEqual({
			platform: [SUPERUSER],
			tenant: [ADMIN, SUPPORT, USER, DRAFT]
		});
	});

	it('reads a missing scope as tenant', () => {
		const role = makeRole('Legacy', 10, { scope: undefined });
		expect(splitRolesByScope([role])).toEqual({ platform: [], tenant: [role] });
	});
});

describe('getYouAreHerePlacement', () => {
	const sections = splitRolesByScope(ROLES);

	it('sits below the caller rank roles of the tenant section', () => {
		expect(getYouAreHerePlacement(sections, 200)).toEqual({ section: 'tenant', index: 1 });
	});

	it('keeps every tied role above the marker', () => {
		const tied = splitRolesByScope([SUPERUSER, ADMIN, makeRole('Auditor', 200), SUPPORT, USER]);
		expect(getYouAreHerePlacement(tied, 200)).toEqual({ section: 'tenant', index: 2 });
	});

	it('sits in the platform section, below the operator role, for an operator', () => {
		expect(getYouAreHerePlacement(sections, 300)).toEqual({ section: 'platform', index: 1 });
	});

	it('sits at the top of the tenant section for a rank between the scopes', () => {
		expect(getYouAreHerePlacement(sections, 250)).toEqual({ section: 'tenant', index: 0 });
	});

	it('sits below every role, rank 0 roles included, for a caller at rank 0', () => {
		expect(getYouAreHerePlacement(sections, 0)).toEqual({ section: 'tenant', index: 4 });
	});

	it('uses the tenant section when there are no platform roles', () => {
		const tenantOnly = splitRolesByScope([ADMIN, USER]);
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

describe('getManageCount', () => {
	it('counts the manageable roles out of the roles below the caller', () => {
		expect(getManageCount(ROLES, 200)).toEqual({ count: 3, total: 3 });
	});

	it('counts locked roles below the caller in the total only', () => {
		const compliance = makeRole('Compliance', 120, { lockReason: 'PermissionsNotHeld' });
		expect(getManageCount([...ROLES, compliance], 200)).toEqual({ count: 3, total: 4 });
	});

	it('finds nothing below a caller at rank 0', () => {
		expect(getManageCount([DRAFT], 0)).toEqual({ count: 1, total: 0 });
	});
});

describe('formatBuiltInRoleRanks', () => {
	it('lists the built-in roles lowest first, platform roles included', () => {
		expect(formatBuiltInRoleRanks(ROLES)).toBe('User 100, Admin 200, Superuser 300');
	});

	it('is empty without built-in roles', () => {
		expect(formatBuiltInRoleRanks([SUPPORT])).toBe('');
	});
});

describe('getHighestCustomRank', () => {
	it('is one below the exclusive ceiling', () => {
		expect(getHighestCustomRank(300)).toBe(299);
	});

	it('is null without a ceiling', () => {
		expect(getHighestCustomRank(null)).toBeNull();
		expect(getHighestCustomRank(undefined)).toBeNull();
	});
});

describe('getNewRoleRankLimit', () => {
	it('is unknown when the authority did not load', () => {
		expect(getNewRoleRankLimit(null)).toBeUndefined();
	});

	it('is bounded by the caller rank', () => {
		expect(getNewRoleRankLimit(makeAuthority())).toEqual({ min: 0, max: 199, hint: 'allowed' });
	});

	it('names the ceiling when it is the bound', () => {
		const authority = makeAuthority({
			rank: 300,
			newRoleRankRange: { min: 0, max: 299, limitedByCeiling: true }
		});
		expect(getNewRoleRankLimit(authority)).toEqual({
			min: 0,
			max: 299,
			hint: 'allowedCeiling'
		});
	});

	it('allows rank 0 only for a null range', () => {
		const authority = makeAuthority({ rank: 0, newRoleRankRange: null });
		expect(getNewRoleRankLimit(authority)).toEqual({ min: 0, max: 0, hint: 'zeroOnly' });
	});

	it('allows rank 0 only for a range ending at 0', () => {
		const authority = makeAuthority({
			rank: 1,
			newRoleRankRange: { min: 0, max: 0, limitedByCeiling: false }
		});
		expect(getNewRoleRankLimit(authority)).toEqual({ min: 0, max: 0, hint: 'zeroOnly' });
	});
});

describe('isRankWithinLimit', () => {
	const limit = { min: 0, max: 199, hint: 'allowed' } as const;

	it('accepts both ends of the range', () => {
		expect(isRankWithinLimit(0, limit)).toBe(true);
		expect(isRankWithinLimit(199, limit)).toBe(true);
	});

	it('rejects a rank above the range', () => {
		expect(isRankWithinLimit(200, limit)).toBe(false);
	});

	it('accepts any rank when the limit is unknown', () => {
		expect(isRankWithinLimit(5000, undefined)).toBe(true);
	});
});
