import { describe, expect, it } from 'vitest';
import type { AdminRole, PermissionGroup } from '$lib/types';
import {
	buildCreateRoleBody,
	buildRoleRankMap,
	buildUpdateRoleBody,
	canManageUser,
	canViewUserAuditTrail,
	formatBuiltInTenantRoleRanks,
	getAssignablePermissionGroups,
	getAuditTrailRestriction,
	getDisplayedRolePermissions,
	getHighestRank,
	getRoleEditorState,
	getRolePermissionsToSave,
	getRoleRank,
	isAuditTrailLoadFailure,
	isPlatformScope,
	parseRoleRank,
	type RoleEditorInput
} from './roles';

/** Creates a minimal AdminRole object for testing: a custom tenant role unless overridden. */
function makeRole(name: string, rank: number, overrides: Partial<AdminRole> = {}): AdminRole {
	return {
		id: '00000000-0000-0000-0000-000000000001',
		name,
		rank,
		isSystem: false,
		scope: 'Tenant',
		userCount: 0,
		permissions: [],
		...overrides
	};
}

/** The roles as the admin roles API lists them: the gapped built-in ranks and two custom roles. */
const API_ROLES: AdminRole[] = [
	makeRole('Superuser', 300, { isSystem: true, scope: 'Platform' }),
	makeRole('Admin', 200, { isSystem: true }),
	makeRole('User', 100, { isSystem: true }),
	makeRole('Support', 150),
	makeRole('Moderator', 0)
];

const RANK_MAP = buildRoleRankMap(API_ROLES);

describe('buildRoleRankMap', () => {
	it('maps each role name to its rank', () => {
		expect(RANK_MAP.get('Superuser')).toBe(300);
		expect(RANK_MAP.get('Admin')).toBe(200);
		expect(RANK_MAP.get('User')).toBe(100);
		expect(RANK_MAP.get('Support')).toBe(150);
		expect(RANK_MAP.get('Moderator')).toBe(0);
	});

	it('returns an empty map for an empty roles list', () => {
		expect(buildRoleRankMap([]).size).toBe(0);
	});

	it('defaults a missing rank to 0', () => {
		const role = makeRole('Custom', 0);
		delete role.rank;
		const map = buildRoleRankMap([role]);
		expect(map.get('Custom')).toBe(0);
	});

	it('skips roles without a name', () => {
		const role = makeRole('Nameless', 200);
		delete role.name;
		const map = buildRoleRankMap([role]);
		expect(map.size).toBe(0);
	});
});

describe('getRoleRank', () => {
	it('returns the rank from the map', () => {
		expect(getRoleRank('Superuser', RANK_MAP)).toBe(300);
		expect(getRoleRank('Admin', RANK_MAP)).toBe(200);
		expect(getRoleRank('User', RANK_MAP)).toBe(100);
	});

	it('returns 0 for unknown roles', () => {
		expect(getRoleRank('Unknown', RANK_MAP)).toBe(0);
	});

	it('returns 0 for an empty role name', () => {
		expect(getRoleRank('', RANK_MAP)).toBe(0);
	});

	it('is case-sensitive (unknown casing ranks 0)', () => {
		expect(getRoleRank('superuser', RANK_MAP)).toBe(0);
		expect(getRoleRank('admin', RANK_MAP)).toBe(0);
	});

	it('returns 0 for any role with an empty map', () => {
		expect(getRoleRank('Superuser', buildRoleRankMap([]))).toBe(0);
	});
});

describe('getHighestRank', () => {
	it('returns the highest rank among roles', () => {
		expect(getHighestRank(['User', 'Admin'], RANK_MAP)).toBe(200);
		expect(getHighestRank(['User', 'Superuser', 'Admin'], RANK_MAP)).toBe(300);
	});

	it('returns 0 for an empty roles list', () => {
		expect(getHighestRank([], RANK_MAP)).toBe(0);
	});

	it('returns 0 when all roles are unknown', () => {
		expect(getHighestRank(['Unknown', 'Viewer'], RANK_MAP)).toBe(0);
	});

	it('returns the rank of a single role', () => {
		expect(getHighestRank(['Admin'], RANK_MAP)).toBe(200);
	});

	it('ignores unknown roles when a known role is present', () => {
		expect(getHighestRank(['Unknown', 'User', 'AnotherUnknown'], RANK_MAP)).toBe(100);
	});

	it('returns 0 for any roles with an empty map', () => {
		expect(getHighestRank(['Superuser', 'Admin'], buildRoleRankMap([]))).toBe(0);
	});
});

describe('canManageUser', () => {
	it('higher rank can manage lower rank', () => {
		expect(canManageUser(['Superuser'], ['Admin'], RANK_MAP)).toBe(true);
		expect(canManageUser(['Superuser'], ['User'], RANK_MAP)).toBe(true);
		expect(canManageUser(['Admin'], ['User'], RANK_MAP)).toBe(true);
	});

	it('lower rank cannot manage higher rank', () => {
		expect(canManageUser(['Admin'], ['Superuser'], RANK_MAP)).toBe(false);
		expect(canManageUser(['User'], ['Admin'], RANK_MAP)).toBe(false);
	});

	it('equal rank cannot manage (strictly greater required)', () => {
		expect(canManageUser(['User'], ['User'], RANK_MAP)).toBe(false);
		expect(canManageUser(['Admin'], ['Admin'], RANK_MAP)).toBe(false);
		expect(canManageUser(['Superuser'], ['Superuser'], RANK_MAP)).toBe(false);
	});

	it('caller without roles cannot manage anyone', () => {
		expect(canManageUser([], ['User'], RANK_MAP)).toBe(false);
	});

	it('caller with rank can manage a target without roles', () => {
		expect(canManageUser(['User'], [], RANK_MAP)).toBe(true);
	});

	it('neither side with roles cannot manage', () => {
		expect(canManageUser([], [], RANK_MAP)).toBe(false);
	});

	it('uses the highest rank on each side', () => {
		expect(canManageUser(['User', 'Admin'], ['User'], RANK_MAP)).toBe(true);
		expect(canManageUser(['Admin'], ['User', 'Superuser'], RANK_MAP)).toBe(false);
	});

	it('unknown caller role cannot manage a ranked target', () => {
		expect(canManageUser(['Moderator'], ['User'], RANK_MAP)).toBe(false);
	});

	it('a custom role ranked between the built-in roles outranks User but not Admin', () => {
		expect(canManageUser(['User', 'Support'], ['User'], RANK_MAP)).toBe(true);
		expect(canManageUser(['User', 'Support'], ['Admin'], RANK_MAP)).toBe(false);
		expect(canManageUser(['Admin'], ['User', 'Support'], RANK_MAP)).toBe(true);
	});

	it('ranked caller can manage an unknown-role target', () => {
		expect(canManageUser(['User'], ['Unknown'], RANK_MAP)).toBe(true);
	});

	it('denies everything with an empty map (roles load failed)', () => {
		const emptyMap = buildRoleRankMap([]);
		expect(canManageUser(['Superuser'], ['User'], emptyMap)).toBe(false);
	});
});

describe('canViewUserAuditTrail', () => {
	const base = {
		callerId: 'caller',
		targetId: 'target',
		rankMap: RANK_MAP,
		ranksKnown: true
	};

	it('allows the caller to view their own trail regardless of rank', () => {
		expect(
			canViewUserAuditTrail({
				...base,
				targetId: 'caller',
				callerRoles: ['User'],
				targetRoles: ['User']
			})
		).toBe(true);
	});

	it('allows a strictly higher-ranked caller', () => {
		expect(canViewUserAuditTrail({ ...base, callerRoles: ['Admin'], targetRoles: ['User'] })).toBe(
			true
		);
	});

	it('denies an equal-rank target', () => {
		expect(canViewUserAuditTrail({ ...base, callerRoles: ['Admin'], targetRoles: ['Admin'] })).toBe(
			false
		);
	});

	it('allows a custom role ranked above User to view a plain user', () => {
		expect(
			canViewUserAuditTrail({ ...base, callerRoles: ['User', 'Support'], targetRoles: ['User'] })
		).toBe(true);
	});

	it('denies a higher-rank target', () => {
		expect(
			canViewUserAuditTrail({ ...base, callerRoles: ['Admin'], targetRoles: ['Superuser'] })
		).toBe(false);
	});

	it('attempts the fetch when ranks are unknown so the server decides', () => {
		expect(
			canViewUserAuditTrail({
				...base,
				rankMap: new Map(),
				ranksKnown: false,
				callerRoles: ['Admin'],
				targetRoles: ['Superuser']
			})
		).toBe(true);
	});

	it('does not treat two missing ids as self', () => {
		expect(
			canViewUserAuditTrail({
				...base,
				callerId: undefined,
				targetId: undefined,
				callerRoles: ['User'],
				targetRoles: ['User']
			})
		).toBe(false);
	});
});

describe('getAuditTrailRestriction', () => {
	it('reports the rank restriction only for the hierarchy code', () => {
		expect(getAuditTrailRestriction('admin_hierarchy_insufficient')).toBe('rank');
	});

	it('reports a missing permission for the permission code', () => {
		expect(getAuditTrailRestriction('auth_insufficient_permissions')).toBe('permission');
	});

	it('reports a missing permission for a 403 without a code', () => {
		expect(getAuditTrailRestriction(null)).toBe('permission');
	});
});

describe('isAuditTrailLoadFailure', () => {
	it('treats a server error or a rate-limited request as a failed load', () => {
		expect(isAuditTrailLoadFailure(500)).toBe(true);
		expect(isAuditTrailLoadFailure(429)).toBe(true);
	});

	it('leaves 403 and 404 to the restricted and not-found states', () => {
		expect(isAuditTrailLoadFailure(403)).toBe(false);
		expect(isAuditTrailLoadFailure(404)).toBe(false);
	});

	it('does not flag a successful response', () => {
		expect(isAuditTrailLoadFailure(200)).toBe(false);
	});
});

describe('getRoleEditorState', () => {
	/** A custom role without users that the caller can fully manage. */
	const manageable: RoleEditorInput = {
		hasRolesManage: true,
		canManage: true,
		canEditDescription: true,
		grantsAllPermissions: false,
		isSystem: false,
		userCount: 0
	};

	it('allows every change on a manageable custom role without users', () => {
		expect(getRoleEditorState(manageable)).toEqual({
			canEditName: true,
			canEditDescription: true,
			canEditRank: true,
			canEditPermissions: true,
			canDelete: true,
			detailsNotice: undefined,
			permissionsNotice: undefined
		});
	});

	it('makes everything read-only without roles.manage, even when the server flags allow it', () => {
		expect(getRoleEditorState({ ...manageable, hasRolesManage: false })).toEqual({
			canEditName: false,
			canEditDescription: false,
			canEditRank: false,
			canEditPermissions: false,
			canDelete: false,
			detailsNotice: 'readOnly',
			permissionsNotice: 'readOnly'
		});
	});

	it('shows the generic read-only notice on a grants-all role without roles.manage', () => {
		expect(
			getRoleEditorState({ ...manageable, hasRolesManage: false, grantsAllPermissions: true })
		).toEqual({
			canEditName: false,
			canEditDescription: false,
			canEditRank: false,
			canEditPermissions: false,
			canDelete: false,
			detailsNotice: 'readOnly',
			permissionsNotice: 'readOnly'
		});
	});

	it('blocks deleting a manageable role that still has users', () => {
		expect(getRoleEditorState({ ...manageable, userCount: 2 })).toEqual({
			canEditName: true,
			canEditDescription: true,
			canEditRank: true,
			canEditPermissions: true,
			canDelete: false,
			detailsNotice: undefined,
			permissionsNotice: undefined
		});
	});

	it('locks the name, rank and deletion of a manageable system role', () => {
		expect(getRoleEditorState({ ...manageable, isSystem: true })).toEqual({
			canEditName: false,
			canEditDescription: true,
			canEditRank: false,
			canEditPermissions: true,
			canDelete: false,
			detailsNotice: undefined,
			permissionsNotice: undefined
		});
	});

	it('limits a held role at the caller rank to its description', () => {
		expect(getRoleEditorState({ ...manageable, canManage: false })).toEqual({
			canEditName: false,
			canEditDescription: true,
			canEditRank: false,
			canEditPermissions: false,
			canDelete: false,
			detailsNotice: 'descriptionOnly',
			permissionsNotice: 'permissionsRank'
		});
	});

	it('explains a held grants-all role by its fixed permissions, not by rank', () => {
		// A Superuser viewing the Superuser role: held at the caller's own rank.
		expect(
			getRoleEditorState({
				...manageable,
				canManage: false,
				grantsAllPermissions: true,
				isSystem: true
			})
		).toEqual({
			canEditName: false,
			canEditDescription: true,
			canEditRank: false,
			canEditPermissions: false,
			canDelete: false,
			detailsNotice: 'descriptionOnly',
			permissionsNotice: 'permissionsFixed'
		});
	});

	it('keeps grants-all permissions fixed even when the caller can manage the role', () => {
		expect(getRoleEditorState({ ...manageable, grantsAllPermissions: true })).toEqual({
			canEditName: true,
			canEditDescription: true,
			canEditRank: true,
			canEditPermissions: false,
			canDelete: true,
			detailsNotice: undefined,
			permissionsNotice: 'permissionsFixed'
		});
	});

	it('locks an unheld role the caller cannot manage', () => {
		expect(
			getRoleEditorState({ ...manageable, canManage: false, canEditDescription: false })
		).toEqual({
			canEditName: false,
			canEditDescription: false,
			canEditRank: false,
			canEditPermissions: false,
			canDelete: false,
			detailsNotice: 'cannotManage',
			permissionsNotice: 'cannotManage'
		});
	});

	it('explains an unheld grants-all role by its fixed permissions', () => {
		// An Admin viewing the Superuser role.
		expect(
			getRoleEditorState({
				...manageable,
				canManage: false,
				canEditDescription: false,
				grantsAllPermissions: true,
				isSystem: true
			})
		).toEqual({
			canEditName: false,
			canEditDescription: false,
			canEditRank: false,
			canEditPermissions: false,
			canDelete: false,
			detailsNotice: 'cannotManage',
			permissionsNotice: 'permissionsFixed'
		});
	});

	it('omits a notice exactly when the card is editable', () => {
		const flags = [false, true];
		const inputs: RoleEditorInput[] = flags.flatMap((hasRolesManage) =>
			flags.flatMap((canManage) =>
				flags.flatMap((canEditDescription) =>
					flags.map((grantsAllPermissions) => ({
						...manageable,
						hasRolesManage,
						canManage,
						canEditDescription,
						grantsAllPermissions
					}))
				)
			)
		);

		for (const input of inputs) {
			const state = getRoleEditorState(input);
			const label = JSON.stringify(input);
			expect(state.permissionsNotice === undefined, label).toBe(state.canEditPermissions);
			expect(state.detailsNotice === undefined, label).toBe(
				input.hasRolesManage && input.canManage
			);
			expect(state.canEditRank, label).toBe(state.canEditName);
		}
	});
});

describe('parseRoleRank', () => {
	it('accepts 0 and positive whole numbers from a number input', () => {
		expect(parseRoleRank(0)).toBe(0);
		expect(parseRoleRank(150)).toBe(150);
	});

	it('accepts a whole number typed as text', () => {
		expect(parseRoleRank(' 42 ')).toBe(42);
	});

	it('rejects an empty field', () => {
		expect(parseRoleRank(null)).toBeUndefined();
		expect(parseRoleRank(undefined)).toBeUndefined();
		expect(parseRoleRank('')).toBeUndefined();
	});

	it('rejects a negative rank, as the server does', () => {
		expect(parseRoleRank(-1)).toBeUndefined();
		expect(parseRoleRank('-5')).toBeUndefined();
	});

	it('rejects a fractional or non-numeric rank', () => {
		expect(parseRoleRank(1.5)).toBeUndefined();
		expect(parseRoleRank('abc')).toBeUndefined();
		expect(parseRoleRank(Number.NaN)).toBeUndefined();
	});

	it('accepts the largest 32-bit value and rejects anything above it', () => {
		expect(parseRoleRank(2_147_483_647)).toBe(2_147_483_647);
		expect(parseRoleRank(2_147_483_648)).toBeUndefined();
	});

	it('leaves the upper limits to the server', () => {
		// The platform ceiling and the caller's own rank are checked server-side only.
		expect(parseRoleRank(300)).toBe(300);
	});
});

describe('formatBuiltInTenantRoleRanks', () => {
	it('lists the built-in tenant roles lowest first, without platform or custom roles', () => {
		expect(formatBuiltInTenantRoleRanks(API_ROLES)).toBe('User 100, Admin 200');
	});

	it('reads a role without a scope as tenant scope', () => {
		const role = makeRole('Admin', 200, { isSystem: true });
		delete role.scope;
		expect(formatBuiltInTenantRoleRanks([role])).toBe('Admin 200');
	});

	it('is empty when no built-in tenant role is listed', () => {
		expect(formatBuiltInTenantRoleRanks([])).toBe('');
		expect(formatBuiltInTenantRoleRanks([makeRole('Support', 150)])).toBe('');
	});
});

describe('getDisplayedRolePermissions', () => {
	const groups: PermissionGroup[] = [
		{ category: 'Users', permissions: ['users.view', 'users.manage'] },
		{ category: 'Roles', permissions: ['roles.view'] },
		{ category: 'Empty' }
	];

	it('shows the stored selection for a regular role', () => {
		const selected = ['users.view'];
		expect(getDisplayedRolePermissions(selected, groups, false)).toBe(selected);
	});

	it('shows every listed permission for a grants-all role, which stores none', () => {
		expect(getDisplayedRolePermissions([], groups, true)).toEqual([
			'users.view',
			'users.manage',
			'roles.view'
		]);
	});

	it('shows nothing for a grants-all role when the permission list failed to load', () => {
		expect(getDisplayedRolePermissions([], [], true)).toEqual([]);
	});
});

/** The permission groups as the server lists them: tenant categories, then platform ones. */
const SCOPED_GROUPS: PermissionGroup[] = [
	{ category: 'Users', scope: 'Tenant', permissions: ['users.view', 'users.manage'] },
	{ category: 'Roles', scope: 'Tenant', permissions: ['roles.view', 'roles.manage'] },
	{
		category: 'OAuthProviders',
		scope: 'Platform',
		permissions: ['oauth_providers.view', 'oauth_providers.manage']
	},
	{ category: 'Jobs', scope: 'Platform', permissions: ['jobs.view', 'jobs.manage'] }
];

describe('isPlatformScope', () => {
	it('marks only the Platform scope, so only platform roles show the Platform badge', () => {
		expect(isPlatformScope('Platform')).toBe(true);
		expect(isPlatformScope('Tenant')).toBe(false);
	});

	it('reads a missing scope as tenant scope', () => {
		expect(isPlatformScope(undefined)).toBe(false);
	});
});

describe('getAssignablePermissionGroups', () => {
	it('hides the platform groups for a tenant role', () => {
		const groups = getAssignablePermissionGroups(SCOPED_GROUPS, 'Tenant');

		expect(groups.map((group) => group.category)).toEqual(['Users', 'Roles']);
	});

	it('hides the platform groups for a role without a scope', () => {
		const groups = getAssignablePermissionGroups(SCOPED_GROUPS, undefined);

		expect(groups.map((group) => group.category)).toEqual(['Users', 'Roles']);
	});

	it('lists every group for a platform role', () => {
		expect(getAssignablePermissionGroups(SCOPED_GROUPS, 'Platform')).toEqual(SCOPED_GROUPS);
	});

	it('still shows every permission checked on a grants-all platform role', () => {
		const groups = getAssignablePermissionGroups(SCOPED_GROUPS, 'Platform');

		expect(getDisplayedRolePermissions([], groups, true)).toEqual([
			'users.view',
			'users.manage',
			'roles.view',
			'roles.manage',
			'oauth_providers.view',
			'oauth_providers.manage',
			'jobs.view',
			'jobs.manage'
		]);
	});
});

describe('getRolePermissionsToSave', () => {
	it('never sends a platform permission for a tenant role', () => {
		const selected = ['users.view', 'jobs.view', 'roles.manage', 'oauth_providers.manage'];

		expect(getRolePermissionsToSave(selected, SCOPED_GROUPS, 'Tenant')).toEqual([
			'users.view',
			'roles.manage'
		]);
	});

	it('never sends a platform permission for a role without a scope', () => {
		expect(
			getRolePermissionsToSave(['users.view', 'jobs.manage'], SCOPED_GROUPS, undefined)
		).toEqual(['users.view']);
	});

	it('sends a tenant role selection without platform permissions unchanged', () => {
		const selected = ['roles.view', 'users.manage'];

		expect(getRolePermissionsToSave(selected, SCOPED_GROUPS, 'Tenant')).toEqual(selected);
	});

	it('sends every selected permission for a platform role', () => {
		const selected = ['users.view', 'jobs.manage', 'oauth_providers.view'];

		expect(getRolePermissionsToSave(selected, SCOPED_GROUPS, 'Platform')).toEqual(selected);
	});

	it('keeps the selection when the permission list failed to load, instead of emptying the role', () => {
		const selected = ['users.view', 'roles.view'];

		expect(getRolePermissionsToSave(selected, [], 'Tenant')).toEqual(selected);
	});
});

describe('buildCreateRoleBody', () => {
	it('trims the text fields and sends the parsed rank', () => {
		expect(
			buildCreateRoleBody({ name: '  Support ', description: ' Help desk ', rank: 150 })
		).toEqual({ body: { name: 'Support', description: 'Help desk', rank: 150 } });
	});

	it('sends an empty description as null and the default rank 0', () => {
		expect(buildCreateRoleBody({ name: 'Support', description: '   ', rank: 0 })).toEqual({
			body: { name: 'Support', description: null, rank: 0 }
		});
	});

	it.each([null, '', -1, 1.5, '2147483648'])('reports rank %s as invalid', (rank) => {
		expect(buildCreateRoleBody({ name: 'Support', description: '', rank })).toEqual({
			rankInvalid: true
		});
	});
});

describe('buildUpdateRoleBody', () => {
	const fields = { name: 'Support', description: 'Help desk', rank: 150 };

	it('sends the name and the parsed rank when both may be changed', () => {
		expect(buildUpdateRoleBody({ ...fields, canEditName: true, canEditRank: true })).toEqual({
			body: { name: 'Support', description: 'Help desk', rank: 150 }
		});
	});

	it('sends no rank when it may not be changed, even the current one', () => {
		// The description-only edit of a held role must not carry a rank, which would be refused
		expect(buildUpdateRoleBody({ ...fields, canEditName: false, canEditRank: false })).toEqual({
			body: { name: null, description: 'Help desk', rank: null }
		});
	});

	it('ignores an invalid rank that may not be changed', () => {
		expect(
			buildUpdateRoleBody({ ...fields, rank: null, canEditName: false, canEditRank: false })
		).toEqual({ body: { name: null, description: 'Help desk', rank: null } });
	});

	it.each([null, '', -1, 1.5])('reports an editable rank %s as invalid', (rank) => {
		expect(buildUpdateRoleBody({ ...fields, rank, canEditName: true, canEditRank: true })).toEqual({
			rankInvalid: true
		});
	});
});
