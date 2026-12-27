import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { createCooldown } from '#lib/state';
import { buttonClassesFor, buttonMarkupFor } from '../../../test-utils';
import type { AdminUser, AuditEvent, PermissionGroup } from '#lib/types';
import { AuditLoadMoreButton } from '#lib/components/common';
import AccountActions from './AccountActions.svelte';
import AuditEventButton from './AuditEventButton.svelte';
import RoleDetailsCard from './RoleDetailsCard.svelte';
import RolePermissionsSection from './RolePermissionsSection.svelte';
import MaskedUserTable from './test-fixtures/MaskedUserTable.svelte';

// Touch targets: the action buttons on the user and role detail pages, the audit timeline
// rows, the shared audit Load more button and the masked email hint on the users table reach 44px.

const USER: AdminUser = {
	id: 'target',
	username: 'target@example.com',
	email: 'target@example.com',
	hasAvatar: false,
	emailConfirmed: true,
	lockoutEnabled: false,
	accessFailedCount: 0,
	isLockedOut: false,
	requiresOperatorRecovery: false,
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

	it('asks for confirmation before locking: Lock Account only opens a dialog', () => {
		const { body } = render(AccountActions, {
			props: { user: USER, canManage: true, cooldown: createCooldown() }
		});

		// An alert dialog trigger, like Delete Account; the lock request only runs from its action
		expect(buttonMarkupFor(body, 'Lock Account')).toContain('data-slot="alert-dialog-trigger"');
		expect(buttonMarkupFor(body, 'Delete Account')).toContain('data-slot="alert-dialog-trigger"');
	});

	it('unlocks in one click: unlocking is the safe direction', () => {
		const { body } = render(AccountActions, {
			props: { user: { ...USER, isLockedOut: true }, canManage: true, cooldown: createCooldown() }
		});

		expect(buttonMarkupFor(body, 'Unlock Account')).not.toContain('dialog-trigger');
	});
});

describe('AuditEventButton', () => {
	const EVENT: AuditEvent = {
		id: 'event',
		action: 'LoginSuccess',
		createdAt: '2026-01-01T00:00:00Z'
	};

	it('renders an audit trail row at least 44px tall, even without a description', () => {
		const { body } = render(AuditEventButton, { props: { event: EVENT, onclick: () => {} } });

		expect(buttonClassesFor(body, 'Signed in')).toContain('min-h-11');
	});

	it('keeps the row content top-aligned with the timeline dot', () => {
		const { body } = render(AuditEventButton, { props: { event: EVENT, onclick: () => {} } });

		expect(buttonClassesFor(body, 'Signed in')).toEqual(
			expect.arrayContaining(['flex', 'items-start', 'text-start'])
		);
	});
});

describe('AuditLoadMoreButton', () => {
	it.each([
		['Show older events', false],
		['Loading...', true]
	])('renders %s at the default size and at least 44px tall', (label, loading) => {
		const { body } = render(AuditLoadMoreButton, { props: { loading, onclick: () => {} } });
		const classes = buttonClassesFor(body, label);

		expect(classes).toContain('min-h-11');
		expect(classes).toContain('h-9');
		expect(classes).not.toContain('h-8');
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
			{ category: 'Users', scope: 'Platform', permissions: ['platform.users.view'] }
		];
		const { body } = render(RolePermissionsSection, {
			props: {
				roleId: 'role',
				roleScope: 'Platform',
				permissionGroups: groups,
				selectedPermissions: [],
				canEditPermissions: true,
				readOnlyMessage: undefined,
				cooldown: createCooldown(),
				grantable: new Set(['platform.users.view'])
			}
		});

		expect(buttonClassesFor(body, 'Save Permissions')).toContain('min-h-11');
	});
});

describe('UserTable', () => {
	it('renders the masked email hint as a 44px square', () => {
		const { body } = render(MaskedUserTable, { props: { users: [USER] } });
		const trigger = /<button[^>]*data-slot="tooltip-trigger"[^>]*>/.exec(body)?.[0];

		expect(trigger).toMatch(/class="[^"]*\bsize-11\b/);
	});
});
