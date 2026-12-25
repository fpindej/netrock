import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import { createCooldown } from '#lib/state';
import type { PermissionGroup, RoleScope } from '#lib/types';
import RolePermissionsSection from './RolePermissionsSection.svelte';

const GROUPS: PermissionGroup[] = [
	{ category: 'Users', scope: 'Tenant', permissions: ['users.view', 'users.manage'] },
	{ category: 'Jobs', scope: 'Platform', permissions: ['jobs.view'] }
];

function renderSection(roleScope: RoleScope, selectedPermissions: string[] = []) {
	return render(RolePermissionsSection, {
		roleId: 'role-1',
		roleScope,
		permissionGroups: GROUPS,
		selectedPermissions,
		canEditPermissions: true,
		readOnlyMessage: undefined,
		cooldown: createCooldown(),
		grantable: new Set(['users.view', 'users.manage', 'jobs.view'])
	});
}

describe('RolePermissionsSection', () => {
	it('hides platform permissions for a tenant role', async () => {
		const screen = await renderSection('Tenant');

		await expect.element(screen.getByRole('heading', { name: 'Users' })).toBeVisible();
		await expect.element(screen.getByRole('checkbox', { name: 'users.view' })).toBeVisible();
		await expect.element(screen.getByRole('checkbox', { name: 'users.manage' })).toBeVisible();
		await expect.element(screen.getByRole('heading', { name: 'Jobs' })).not.toBeInTheDocument();
		await expect
			.element(screen.getByRole('checkbox', { name: 'jobs.view' }))
			.not.toBeInTheDocument();
		await expect.element(screen.getByText(/^Platform permission groups \(Jobs\)/)).toBeVisible();
	});

	it('shows tenant and platform permissions for a platform role', async () => {
		const screen = await renderSection('Platform');

		await expect.element(screen.getByRole('heading', { name: 'Users' })).toBeVisible();
		await expect.element(screen.getByRole('heading', { name: 'Jobs' })).toBeVisible();
		await expect.element(screen.getByRole('checkbox', { name: 'jobs.view' })).toBeVisible();
		await expect.element(screen.getByText(/^Platform permission groups/)).not.toBeInTheDocument();
	});

	it('saves the edited selection of a tenant role without platform permissions', async () => {
		const put = vi
			.spyOn(browserClient, 'PUT')
			.mockResolvedValue({ data: undefined, response: new Response(null, { status: 204 }) });
		const success = vi.spyOn(toast, 'success');
		const screen = await renderSection('Tenant', ['users.view', 'jobs.view']);

		await screen.getByRole('checkbox', { name: 'users.manage' }).click();
		await screen.getByRole('button', { name: 'Save Permissions' }).click();

		await vi.waitFor(() =>
			expect(success).toHaveBeenCalledExactlyOnceWith('Permissions updated successfully')
		);
		expect(put).toHaveBeenCalledExactlyOnceWith('/api/v1/admin/roles/{id}/permissions', {
			params: { path: { id: 'role-1' } },
			body: { permissions: ['users.view', 'users.manage'] }
		});
	});
});
