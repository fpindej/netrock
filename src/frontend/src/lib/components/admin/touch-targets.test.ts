import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { createCooldown } from '$lib/state';
import { buttonClassesFor } from '../../../test-utils';
import type { AdminUser, PermissionGroup } from '$lib/types';
import AccountActions from './AccountActions.svelte';
import RoleDetailsCard from './RoleDetailsCard.svelte';
import RolePermissionsSection from './RolePermissionsSection.svelte';

// Touch targets: every action button on the user and role detail pages reaches 44px.

const USER: AdminUser = {
	id: 'target',
	username: 'target@example.com',
	email: 'target@example.com',
	hasAvatar: false,
	emailConfirmed: true,
	lockoutEnabled: false,
	accessFailedCount: 0,
	isLockedOut: false,
	twoFactorEnabled: false,
	roles: ['User']
};

describe('AccountActions', () => {
	it.each([
		['Lock Account', false],
		['Unlock Account', true],
		['Send Password Reset', false],
		['Delete Account', false]
	])('renders %s at least 44px tall', (label, isLockedOut) => {
		const { body } = render(AccountActions, {
			props: { user: { ...USER, isLockedOut }, canManage: true, cooldown: createCooldown() }
		});

		expect(buttonClassesFor(body, label)).toContain('min-h-11');
	});
});

describe('RoleDetailsCard', () => {
	it('renders Save Details at least 44px tall', () => {
		const { body } = render(RoleDetailsCard, {
			props: {
				roleId: 'role',
				name: 'Support',
				description: '',
				isSystem: false,
				canEditName: true,
				canEditDescription: true,
				cooldown: createCooldown()
			}
		});

		expect(buttonClassesFor(body, 'Save Details')).toContain('min-h-11');
	});
});

describe('RolePermissionsSection', () => {
	it('renders Save Permissions at least 44px tall', () => {
		const groups: PermissionGroup[] = [
			{ category: 'Users', scope: 'Tenant', permissions: ['users.view'] }
		];
		const { body } = render(RolePermissionsSection, {
			props: {
				roleId: 'role',
				roleScope: 'Tenant',
				permissionGroups: groups,
				selectedPermissions: [],
				canEditPermissions: true,
				readOnlyMessage: undefined,
				cooldown: createCooldown(),
				grantable: new Set(['users.view'])
			}
		});

		expect(buttonClassesFor(body, 'Save Permissions')).toContain('min-h-11');
	});
});
