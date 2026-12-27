import { afterEach, expect, it } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { createCooldown } from '#lib/state';
import CreateUserDialog from './CreateUserDialog.svelte';
import CreateRoleDialog from './CreateRoleDialog.svelte';
import JobExecutionHistory from './JobExecutionHistory.svelte';
import RoleLadderItem from './RoleLadderItem.svelte';
import UserTable from './UserTable.svelte';
import UserDetailCards from './UserDetailCards.svelte';
import RolePermissionsSection from './RolePermissionsSection.svelte';
import '../../../styles/index.css';

const originalLocale = getLocale;
afterEach(() => {
	overwriteGetLocale(originalLocale);
	document.documentElement.classList.remove('dark');
});

it.each([
	{ width: 375, locale: 'cs', dark: true },
	{ width: 1440, locale: 'en', dark: false }
] as const)(
	'keeps masked details and permission edits usable at $width px in $locale',
	async ({ width, locale, dark }) => {
		await page.viewport(width, 900);
		overwriteGetLocale(() => locale);
		document.documentElement.classList.toggle('dark', dark);
		const screen = await render(UserDetailCards, {
			currentUser: {
				id: 'operator',
				username: 'operator',
				email: 'operator@example.com',
				roles: [],
				permissions: ['platform.users.view', 'platform.users.manage'],
				hasAvatar: false,
				hasPassword: true,
				emailConfirmed: true,
				twoFactorEnabled: false,
				linkedProviders: []
			},
			user: {
				id: 'target',
				username: 'hidden@example.com',
				email: 'hidden@example.com',
				firstName: 'Alexandra'.repeat(10),
				roles: [],
				emailConfirmed: true,
				hasAvatar: false,
				isLockedOut: false,
				requiresOperatorRecovery: false,
				lockoutEnabled: false,
				accessFailedCount: 0,
				twoFactorEnabled: false
			},
			assignment: {
				relation: 'CallerOutranks',
				callerRank: 200,
				targetRank: 0,
				callerHighestRoles: [{ id: 'support', name: 'Support' }],
				targetHighestRoles: [],
				canManage: true,
				canAssignRoles: false,
				canManageTwoFactor: false,
				canViewAuditTrail: false,
				currentRoles: [],
				assignableRoles: []
			}
		});
		const cs = locale === 'cs';
		const info = screen
			.getByText(cs ? 'Informace o účtu' : 'Account Information')
			.element()
			.getBoundingClientRect();
		const roles = screen
			.getByText(cs ? 'Správa rolí' : 'Role Management')
			.element()
			.getBoundingClientRect();
		if (width < 600) expect(roles.top).toBeGreaterThan(info.bottom);
		else expect(roles.top).toBe(info.top);
		expect(document.body.textContent).not.toContain('hidden@example.com');
		const remove = screen.getByRole('button', { name: cs ? 'Smazat účet' : 'Delete Account' });
		expect(remove.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
		await screen.unmount();

		const editor = await render(RolePermissionsSection, {
			roleId: 'reviewer',
			roleScope: 'Platform',
			permissionGroups: [
				{
					category: 'Users',
					scope: 'Platform',
					permissions: ['platform.users.view', 'platform.users.manage']
				}
			],
			selectedPermissions: [],
			canEditPermissions: true,
			readOnlyMessage: undefined,
			cooldown: createCooldown(),
			grantable: new Set(['platform.users.view'])
		});
		const view = editor.getByRole('checkbox', { name: 'platform.users.view' });
		(view.element() as HTMLElement).focus();
		await userEvent.keyboard(' ');
		await expect.element(view).toBeChecked();
		await expect
			.element(editor.getByRole('checkbox', { name: 'platform.users.manage' }))
			.toBeDisabled();
		await expect
			.element(editor.getByRole('button', { name: cs ? 'Uložit oprávnění' : 'Save Permissions' }))
			.toBeEnabled();
		expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
	}
);

it.each([
	['Invite User', CreateUserDialog],
	['Create Role', CreateRoleDialog]
] as const)('keeps %s and cancellation reachable in landscape', async (_, Dialog) => {
	await page.viewport(568, 320);
	overwriteGetLocale(() => 'cs');
	await render(Dialog, { open: true, userId: 'operator' });
	const dialog = page.getByRole('dialog');
	await expect.element(dialog).toBeVisible();
	const bounds = dialog.element().getBoundingClientRect();
	expect(bounds.top).toBeGreaterThanOrEqual(0);
	expect(bounds.bottom).toBeLessThanOrEqual(innerHeight);
	await dialog.getByRole('button', { name: 'Zrušit' }).click();
	await expect.element(dialog).not.toBeInTheDocument();
});

it('keeps long role names inside the ladder and the user row on phones', async () => {
	await page.viewport(320, 640);
	const name = 'PermissionsAndAccountsOperationsReviewers';
	const ladder = await render(RoleLadderItem, {
		role: {
			name,
			id: 'support',
			rank: 20,
			isSystem: false,
			scope: 'Platform',
			userCount: 1,
			permissions: [],
			grantsAllPermissions: false,
			canManage: true,
			canEditDescription: true,
			heldByCaller: false,
			missingPermissions: []
		}
	});
	expect(
		ladder.getByText(name, { exact: true }).element().getBoundingClientRect().right
	).toBeLessThanOrEqual(innerWidth);
	await ladder.unmount();
	const table = await render(UserTable, {
		users: [
			{
				id: 'one',
				username: 'a@example.com',
				email: 'a@example.com',
				roles: [name],
				emailConfirmed: true,
				hasAvatar: false,
				isLockedOut: false,
				requiresOperatorRecovery: false,
				lockoutEnabled: false,
				accessFailedCount: 0,
				twoFactorEnabled: false
			}
		]
	});
	const badge = table.getByText(name, { exact: true }).first().element();
	expect(badge.getBoundingClientRect().right).toBeLessThanOrEqual(innerWidth);
	expect(badge.scrollWidth).toBe(badge.clientWidth);
});

it('keeps execution errors in view beside a tablet sidebar', async () => {
	await page.viewport(820, 1024);
	overwriteGetLocale(() => 'cs');
	const screen = await render(JobExecutionHistory, {
		executions: [
			{
				jobId: 'one',
				status: 'Failed',
				startedAt: '2026-03-15T12:00:00Z',
				error: 'Synthetic timeout'
			}
		]
	});
	screen.container.style.width = '516px';
	const trigger = screen.getByRole('button');
	await expect.element(trigger).toBeVisible();
	expect(trigger.element().getBoundingClientRect().right).toBeLessThanOrEqual(
		screen.container.getBoundingClientRect().right
	);
	await trigger.click();
	await expect.element(page.getByRole('dialog').getByText('Synthetic timeout')).toBeVisible();
});
