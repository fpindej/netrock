import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { beforeNavigate, goto, refreshAll } from '$app/navigation';
import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import { createCooldown } from '#lib/state';
import type { PermissionGroup, RoleScope } from '#lib/types';
import RolePermissionsSection from './RolePermissionsSection.svelte';

const GROUPS: PermissionGroup[] = [
	{
		category: 'Users',
		scope: 'Tenant',
		permissions: ['platform.users.view', 'platform.users.manage']
	},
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
		grantable: new Set(['platform.users.view', 'platform.users.manage', 'jobs.view'])
	});
}

describe('RolePermissionsSection', () => {
	it('hides platform permissions for a tenant role', async () => {
		const screen = await renderSection('Tenant');

		await expect.element(screen.getByRole('heading', { name: 'Users' })).toBeVisible();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.view' }))
			.toBeVisible();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.manage' }))
			.toBeVisible();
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

	it('previews grants and revocations, guards navigation and discards edits', async () => {
		const screen = await renderSection('Tenant', ['platform.users.view']);
		const save = screen.getByRole('button', { name: 'Save Permissions' });
		await expect.element(save).toBeDisabled();
		await screen.getByRole('checkbox', { name: 'platform.users.view' }).click();
		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		await expect.element(screen.getByText('Grant access to platform.users.manage')).toBeVisible();
		await expect.element(screen.getByText('Revoke access to platform.users.view')).toBeVisible();
		const cancel = vi.fn();
		const navigate = vi.mocked(beforeNavigate).mock.calls.at(-1)?.[0];
		navigate?.({ cancel, willUnload: true } as never);
		expect(cancel).toHaveBeenCalledOnce();
		await screen.getByRole('button', { name: 'Discard changes' }).click();
		await expect.element(save).toBeDisabled();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.view' }))
			.toBeChecked();
		navigate?.({ cancel, willUnload: true } as never);
		expect(cancel).toHaveBeenCalledOnce();
	});

	it('keeps unsaved edits with an explanation when access changes', async () => {
		const screen = await renderSection('Tenant');
		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		await screen.rerender({ canEditPermissions: false });
		await expect.element(screen.getByText(/^Permissions or your access changed/)).toBeVisible();
		await expect
			.element(screen.getByRole('button', { name: 'Save Permissions' }))
			.not.toBeInTheDocument();
		await screen.rerender({ canEditPermissions: true });
		await expect.element(screen.getByText('Grant access to platform.users.manage')).toBeVisible();
	});

	it('asks before following an external link and preserves edits on cancel', async () => {
		const screen = await renderSection('Tenant');
		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		const navigate = vi.mocked(beforeNavigate).mock.calls.at(-1)?.[0];
		const cancel = vi.fn();
		navigate?.({
			type: 'link',
			willUnload: true,
			to: { url: new URL('https://example.com') },
			cancel
		} as never);
		expect(cancel).toHaveBeenCalledOnce();
		await expect.element(screen.getByRole('alertdialog')).toBeVisible();
		await screen.getByRole('button', { name: 'Cancel' }).click();
		await expect.element(screen.getByText('Grant access to platform.users.manage')).toBeVisible();
	});

	it('resumes the requested internal link only after confirming discard', async () => {
		const screen = await renderSection('Tenant');
		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		const navigate = vi.mocked(beforeNavigate).mock.calls.at(-1)?.[0];
		const url = new URL('/admin/roles', location.origin);
		vi.mocked(goto).mockClear();
		navigate?.({ type: 'link', willUnload: false, to: { url }, cancel: vi.fn() } as never);
		expect(goto).not.toHaveBeenCalled();
		await screen.getByRole('alertdialog').getByRole('button', { name: 'Discard changes' }).click();
		expect(goto).toHaveBeenCalledExactlyOnceWith(url);
	});

	it('blocks a stale draft until the operator accepts the refreshed permissions', async () => {
		const screen = await renderSection('Tenant');
		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		await screen.rerender({ selectedPermissions: ['platform.users.view'] });
		await expect.element(screen.getByText(/^Permissions or your access changed/)).toBeVisible();
		await expect.element(screen.getByRole('button', { name: 'Save Permissions' })).toBeDisabled();
		await screen.getByRole('button', { name: 'Discard changes' }).click();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.view' }))
			.toBeChecked();
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.manage' }))
			.not.toBeChecked();
	});

	it('refreshes after a conflict and retains edits when the server grants are unchanged', async () => {
		vi.spyOn(browserClient, 'PUT').mockResolvedValue({
			response: new Response(null, { status: 400 }),
			error: { code: 'roles_permissions_update_conflict' }
		} as never);
		vi.mocked(refreshAll).mockClear();
		const screen = await renderSection('Tenant');
		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		await screen.getByRole('button', { name: 'Save Permissions' }).click();
		await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
		await expect.element(screen.getByText('Grant access to platform.users.manage')).toBeVisible();
	});

	it('saves the edited selection of a tenant role without platform permissions', async () => {
		const put = vi
			.spyOn(browserClient, 'PUT')
			.mockResolvedValue({ data: undefined, response: new Response(null, { status: 204 }) });
		const success = vi.spyOn(toast, 'success');
		const refresh = Promise.withResolvers<void>();
		vi.mocked(refreshAll).mockReturnValueOnce(refresh.promise);
		const screen = await renderSection('Tenant', ['platform.users.view', 'jobs.view']);

		await screen.getByRole('checkbox', { name: 'platform.users.manage' }).click();
		await screen.getByRole('button', { name: 'Save Permissions' }).click();

		await vi.waitFor(() =>
			expect(success).toHaveBeenCalledExactlyOnceWith('Permissions updated successfully')
		);
		await expect
			.element(screen.getByRole('checkbox', { name: 'platform.users.manage' }))
			.toBeChecked();
		refresh.resolve();
		expect(put).toHaveBeenCalledExactlyOnceWith('/api/v1/admin/roles/{id}/permissions', {
			params: { path: { id: 'role-1' } },
			body: {
				permissions: ['platform.users.view', 'platform.users.manage'],
				expectedPermissions: ['platform.users.view']
			}
		});
	});
});
