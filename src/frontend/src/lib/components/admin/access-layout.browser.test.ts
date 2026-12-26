import { afterEach, expect, it } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { createCooldown } from '#lib/state';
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
				permissions: ['users.view', 'users.manage'],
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
			roleScope: 'Tenant',
			permissionGroups: [
				{ category: 'Users', scope: 'Tenant', permissions: ['users.view', 'users.manage'] }
			],
			selectedPermissions: [],
			canEditPermissions: true,
			readOnlyMessage: undefined,
			cooldown: createCooldown(),
			grantable: new Set(['users.view'])
		});
		const view = editor.getByRole('checkbox', { name: 'users.view' });
		(view.element() as HTMLElement).focus();
		await userEvent.keyboard(' ');
		await expect.element(view).toBeChecked();
		await expect.element(editor.getByRole('checkbox', { name: 'users.manage' })).toBeDisabled();
		await expect
			.element(editor.getByRole('button', { name: cs ? 'Uložit oprávnění' : 'Save Permissions' }))
			.toBeEnabled();
		expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
	}
);
