import { describe, expect, it } from 'vitest';
import type { PermissionGroup } from '$lib/types';
import {
	buildCreateRoleBody,
	buildUpdateRoleBody,
	getAssignablePermissionGroups,
	getAuditTrailRestriction,
	getDisplayedRolePermissions,
	getRoleEditorState,
	getRolePermissionsToSave,
	isAuditTrailLoadFailure,
	isPlatformScope,
	getHiddenPlatformGroupNames,
	getGrantablePermissions,
	type RoleEditorInput
} from './roles';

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
		userCount: 0,
		positionChangeable: true
	};

	it('allows every change on a manageable custom role without users', () => {
		expect(getRoleEditorState(manageable)).toEqual({
			canEditName: true,
			canEditDescription: true,
			canMove: true,
			canEditPermissions: true,
			showsDelete: true,
			canDelete: true,
			detailsNotice: undefined,
			permissionsNotice: undefined
		});
	});

	it('makes everything read-only without roles.manage, even when the server flags allow it', () => {
		expect(getRoleEditorState({ ...manageable, hasRolesManage: false })).toEqual({
			canEditName: false,
			canEditDescription: false,
			canMove: false,
			canEditPermissions: false,
			showsDelete: false,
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
			canMove: false,
			canEditPermissions: false,
			showsDelete: false,
			canDelete: false,
			detailsNotice: 'readOnly',
			permissionsNotice: 'readOnly'
		});
	});

	it('blocks deleting a manageable role that still has users', () => {
		expect(getRoleEditorState({ ...manageable, userCount: 2 })).toEqual({
			canEditName: true,
			canEditDescription: true,
			canMove: true,
			canEditPermissions: true,
			showsDelete: true,
			canDelete: false,
			detailsNotice: undefined,
			permissionsNotice: undefined
		});
	});

	it('locks the name, level and deletion of a manageable system role', () => {
		expect(getRoleEditorState({ ...manageable, isSystem: true })).toEqual({
			canEditName: false,
			canEditDescription: true,
			canMove: false,
			canEditPermissions: true,
			showsDelete: false,
			canDelete: false,
			detailsNotice: undefined,
			permissionsNotice: undefined
		});
	});

	it('limits a held role at the caller rank to its description', () => {
		expect(getRoleEditorState({ ...manageable, canManage: false })).toEqual({
			canEditName: false,
			canEditDescription: true,
			canMove: false,
			canEditPermissions: false,
			showsDelete: false,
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
			canMove: false,
			canEditPermissions: false,
			showsDelete: false,
			canDelete: false,
			detailsNotice: 'descriptionOnly',
			permissionsNotice: 'permissionsFixed'
		});
	});

	it('keeps grants-all permissions fixed even when the caller can manage the role', () => {
		expect(getRoleEditorState({ ...manageable, grantsAllPermissions: true })).toEqual({
			canEditName: true,
			canEditDescription: true,
			canMove: true,
			canEditPermissions: false,
			showsDelete: true,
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
			canMove: false,
			canEditPermissions: false,
			showsDelete: false,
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
			canMove: false,
			canEditPermissions: false,
			showsDelete: false,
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
			expect(state.canMove, label).toBe(state.canEditName);
			expect(state.showsDelete, label).toBe(state.canEditName);
		}
	});

	it('offers Move only when the server says the position can change', () => {
		const state = getRoleEditorState({ ...manageable, positionChangeable: false });
		expect(state.canMove).toBe(false);
		expect(state.canEditName).toBe(true);
		expect(state.showsDelete).toBe(true);
	});

	it('never offers Move on a system role, even with a position the server calls changeable', () => {
		expect(getRoleEditorState({ ...manageable, isSystem: true }).canMove).toBe(false);
	});
});

describe('getDisplayedRolePermissions', () => {
	const groups: PermissionGroup[] = [
		{ category: 'Users', scope: 'Tenant', permissions: ['users.view', 'users.manage'] },
		{ category: 'Roles', scope: 'Tenant', permissions: ['roles.view'] },
		{ category: 'Empty', scope: 'Tenant', permissions: [] }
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
	it('trims the text fields and sends no rank, so the role starts in No authority', () => {
		const body = buildCreateRoleBody({ name: '  Support ', description: ' Help desk ' });

		expect(body).toEqual({ name: 'Support', description: 'Help desk' });
		expect(body).not.toHaveProperty('rank');
	});

	it('sends an empty description as null', () => {
		expect(buildCreateRoleBody({ name: 'Support', description: '   ' })).toEqual({
			name: 'Support',
			description: null
		});
	});
});

describe('buildUpdateRoleBody', () => {
	const fields = { name: 'Support', description: 'Help desk' };

	it('sends the name when it may be changed, and never a rank', () => {
		const body = buildUpdateRoleBody({ ...fields, canEditName: true });
		expect(body).toEqual({ name: 'Support', description: 'Help desk' });
		// The server keeps the position when the request has no rank; Move changes it.
		expect(body).not.toHaveProperty('rank');
	});

	it('sends a null name when it may not be changed, as for a held role', () => {
		const body = buildUpdateRoleBody({ ...fields, canEditName: false });
		expect(body).toEqual({ name: null, description: 'Help desk' });
		expect(body).not.toHaveProperty('rank');
	});
});

// --- Role detail permissions (#603) ---

describe('getHiddenPlatformGroupNames', () => {
	const groups: PermissionGroup[] = [
		{ category: 'Users', scope: 'Tenant', permissions: ['users.view'] },
		{ category: 'Jobs', scope: 'Platform', permissions: ['jobs.view'] },
		{ category: 'OAuth Providers', scope: 'Platform', permissions: ['oauth_providers.view'] }
	];

	it('names the platform groups hidden from a tenant role', () => {
		expect(getHiddenPlatformGroupNames(groups, 'Tenant')).toEqual(['Jobs', 'OAuth Providers']);
	});

	it('hides nothing from a platform role', () => {
		expect(getHiddenPlatformGroupNames(groups, 'Platform')).toEqual([]);
	});
});

describe('getGrantablePermissions', () => {
	it('is null when the permissions are not editable, whatever the server lists', () => {
		expect(getGrantablePermissions(false, ['users.view'])).toBeNull();
	});

	it('is the grantable set when the permissions are editable', () => {
		expect(getGrantablePermissions(true, ['users.view'])).toEqual(new Set(['users.view']));
		expect(getGrantablePermissions(true, undefined)).toEqual(new Set());
	});

	it('is null for a role the session cannot manage even when the server says it can', () => {
		const editor = getRoleEditorState({
			hasRolesManage: false,
			canManage: true,
			canEditDescription: true,
			grantsAllPermissions: false,
			isSystem: false,
			userCount: 0,
			positionChangeable: true
		});

		expect(getGrantablePermissions(editor.canEditPermissions, ['users.view'])).toBeNull();
	});
});
