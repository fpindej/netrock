import { expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { refreshAll } from '$app/navigation';
import { browserClient } from '#lib/api';
import { createCooldown } from '#lib/state';
import type { AssignableRole, AdminUser } from '#lib/types';
import AssignRoleSelect from './AssignRoleSelect.svelte';
import RoleManagement from './RoleManagement.svelte';

const role: AssignableRole = {
	id: 'reviewer',
	name: 'Reviewer',
	rank: 10,
	scope: 'Platform',
	isSystem: false,
	canAssign: true,
	lockReason: null,
	missingPermissions: []
};

it('omits historical roles even if the response permits assignment and removal', async () => {
	const legacy = { ...role, id: 'legacy', name: 'Legacy', scope: 'Tenant' as const };
	const screen = await render(RoleManagement, {
		user: { id: 'target', emailConfirmed: true } as AdminUser,
		assignment: {
			relation: 'CallerOutranks',
			callerRank: 100,
			targetRank: 10,
			callerHighestRoles: [],
			targetHighestRoles: [],
			canAssignRoles: true,
			canManage: false,
			canManageTwoFactor: false,
			canViewAuditTrail: false,
			currentRoles: [{ ...legacy, canRemove: true }],
			assignableRoles: [{ ...legacy, id: 'other-legacy' }, role]
		},
		cooldown: createCooldown()
	});
	await expect.element(screen.getByText('Legacy')).not.toBeInTheDocument();
	await screen.getByRole('combobox').click();
	await expect.element(screen.getByRole('option', { name: /Legacy/ })).not.toBeInTheDocument();
	await screen.getByRole('option', { name: /Reviewer/ }).click();
});

it('withdraws a selected assignment after the server locks the role', async () => {
	const screen = await render(AssignRoleSelect, {
		userId: 'target',
		callerRank: 100,
		roles: [role],
		cooldown: createCooldown()
	});
	await screen.getByRole('combobox').click();
	await screen.getByRole('option', { name: /Reviewer/ }).click();
	const assign = screen.getByRole('button', { name: 'Assign Role' });
	await expect.element(assign).toBeEnabled();
	await screen.rerender({ roles: [{ ...role, canAssign: false }] });
	await expect.element(assign).toBeDisabled();
});

it('keeps the selected role ID when a role is renamed and never selects a replacement by name', async () => {
	const put = vi.spyOn(browserClient, 'PUT').mockResolvedValueOnce({
		response: new Response(null, { status: 204 })
	} as never);
	const screen = await render(AssignRoleSelect, {
		userId: 'target',
		callerRank: 100,
		roles: [role],
		cooldown: createCooldown()
	});
	await screen.getByRole('combobox').click();
	await screen.getByRole('option', { name: /Reviewer/ }).click();
	const assign = screen.getByRole('button', { name: 'Assign Role' });
	await screen.rerender({ roles: [{ ...role, id: 'replacement' }] });
	await expect.element(assign).toBeDisabled();
	await screen.rerender({
		roles: [
			{ ...role, name: 'Editor' },
			{ ...role, id: 'replacement' }
		]
	});
	await expect.element(screen.getByRole('combobox')).toHaveTextContent('Editor');
	await assign.click();
	expect(put).toHaveBeenCalledExactlyOnceWith(
		'/api/v1/admin/users/{id}/role-assignments/{roleId}',
		{
			params: { path: { id: 'target', roleId: role.id } }
		}
	);
});

it('recovers after a stale removal without claiming success', async () => {
	vi.mocked(refreshAll).mockClear();
	const removeRequest = vi.spyOn(browserClient, 'DELETE').mockResolvedValueOnce({
		response: new Response(null, { status: 400 }),
		error: { code: 'admin_role_not_assigned' }
	} as never);
	const screen = await render(RoleManagement, {
		user: { id: 'target', emailConfirmed: true } as AdminUser,
		assignment: {
			relation: 'CallerOutranks',
			callerRank: 100,
			targetRank: 10,
			callerHighestRoles: [],
			targetHighestRoles: [],
			canAssignRoles: true,
			canManage: false,
			canManageTwoFactor: false,
			canViewAuditTrail: false,
			currentRoles: [{ ...role, canRemove: true }],
			assignableRoles: []
		},
		cooldown: createCooldown()
	});
	const remove = screen.getByRole('button', { name: 'Remove Reviewer' });
	await remove.click();
	expect(removeRequest).toHaveBeenCalledExactlyOnceWith(
		'/api/v1/admin/users/{id}/role-assignments/{roleId}',
		{
			params: { path: { id: 'target', roleId: role.id } }
		}
	);
	await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
	await expect.element(remove).toBeEnabled();
});
