import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import type { PermissionGroup } from '#lib/types';
import RolePermissionEditor from './RolePermissionEditor.svelte';

const GROUPS: PermissionGroup[] = [
	{
		category: 'Users',
		scope: 'Platform',
		permissions: ['platform.users.view', 'platform.users.manage']
	},
	{ category: 'Roles', scope: 'Platform', permissions: ['platform.roles.view'] }
];

describe('RolePermissionEditor', () => {
	it('renders a heading per category and a checkbox per permission', async () => {
		const screen = await render(RolePermissionEditor, {
			permissionGroups: GROUPS,
			selected: ['platform.users.view'],
			grantable: null,
			onchange: vi.fn()
		});

		await expect.element(screen.getByRole('heading', { name: 'Users' })).toBeVisible();
		await expect.element(screen.getByRole('heading', { name: 'Roles' })).toBeVisible();
		expect(screen.getByRole('heading').elements()).toHaveLength(2);
		expect(screen.getByRole('checkbox').elements()).toHaveLength(3);
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.view' }))
			.toBeChecked();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.manage' }))
			.not.toBeChecked();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.roles.view' }))
			.not.toBeChecked();
	});

	it.each([
		{
			action: 'adds',
			permission: 'platform.roles.view',
			expected: ['platform.users.view', 'platform.roles.view']
		},
		{ action: 'removes', permission: 'platform.users.view', expected: [] }
	])('$action the toggled permission', async ({ permission, expected }) => {
		const onchange = vi.fn();
		const screen = await render(RolePermissionEditor, {
			permissionGroups: GROUPS,
			selected: ['platform.users.view'],
			grantable: null,
			onchange
		});

		await screen.getByRole('checkbox', { name: permission }).click();

		expect(onchange).toHaveBeenCalledExactlyOnceWith(expected);
	});

	it.each([
		{ reason: 'the editor is disabled', disabled: true, grantable: null },
		{
			reason: 'the caller does not hold the permission',
			disabled: false,
			grantable: new Set(['platform.users.view'])
		}
	])('blocks toggling when $reason', async ({ disabled, grantable }) => {
		const onchange = vi.fn();
		const screen = await render(RolePermissionEditor, {
			permissionGroups: GROUPS,
			selected: [],
			disabled,
			grantable,
			onchange
		});
		const checkbox = screen.getByRole('checkbox', { name: 'platform.roles.view' });

		await expect.element(checkbox).toBeDisabled();
		await checkbox.click({ force: true });

		expect(onchange).not.toHaveBeenCalled();
		await expect.element(checkbox).not.toBeChecked();
	});
});
