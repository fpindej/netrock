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
	scope: 'Tenant',
	isSystem: false,
	canAssign: true,
	lockReason: null,
	missingPermissions: []
};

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

it('recovers after a stale removal without claiming success', async () => {
	vi.mocked(refreshAll).mockClear();
	vi.spyOn(browserClient, 'DELETE').mockResolvedValueOnce({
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
	await vi.waitFor(() => expect(refreshAll).toHaveBeenCalledOnce());
	await expect.element(remove).toBeEnabled();
});
