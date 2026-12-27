import { afterEach, expect, it, vi } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import UserDetailCards from './UserDetailCards.svelte';
import '../../../styles/index.css';

const originalLocale = getLocale;
afterEach(() => {
	overwriteGetLocale(originalLocale);
	vi.restoreAllMocks();
});

const incident = { userId: 'target', lockId: 'original', lockedAt: '2026-10-10T12:00:00Z' };
const account = {
	username: 'Alex',
	email: 'alex@example.test',
	hasAvatar: false,
	emailConfirmed: true,
	twoFactorEnabled: false,
	roles: []
};

it.each([
	{ width: 375, locale: 'cs', label: 'Obnovit přístup správce' },
	{ width: 1366, locale: 'en', label: 'Recover operator' }
] as const)(
	'pins confirmation to the exact incident at $width px in $locale',
	async ({ width, locale, label }) => {
		await page.viewport(width, 870);
		overwriteGetLocale(() => locale);
		const post = vi
			.spyOn(browserClient, 'POST')
			.mockResolvedValueOnce({ response: new Response(null, { status: 204 }) } as never);
		const screen = await render(UserDetailCards, {
			currentUser: {
				...account,
				id: 'peer',
				permissions: [
					'platform_operators.recover',
					'platform.users.view',
					'platform.users.view_pii'
				],
				hasPassword: true,
				linkedProviders: []
			},
			user: {
				...account,
				id: 'target',
				isLockedOut: true,
				requiresOperatorRecovery: true,
				lockoutEnabled: true,
				accessFailedCount: 0
			},
			assignment: {
				relation: 'SameRank',
				callerRank: 300,
				targetRank: 300,
				callerHighestRoles: [],
				targetHighestRoles: [],
				canManage: false,
				canAssignRoles: false,
				canManageTwoFactor: false,
				canViewAuditTrail: false,
				currentRoles: [],
				assignableRoles: []
			},
			recovery: incident
		});
		const trigger = screen.getByRole('button', { name: label });
		expect(trigger.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		await trigger.click();
		const dialog = page.getByRole('alertdialog');
		await expect.element(dialog).toBeVisible();
		expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
		await screen.rerender({ recovery: { ...incident, lockId: 'replacement' } });
		await expect.element(dialog).not.toBeInTheDocument();
		expect(post).not.toHaveBeenCalled();
		await trigger.click();
		await dialog.getByRole('button', { name: label }).click();
		expect(post).toHaveBeenCalledExactlyOnceWith(
			'/api/v1/admin/platform-operators/{id}/locks/{lockId}/recover',
			{ params: { path: { id: 'target', lockId: 'replacement' } } }
		);
		await screen.rerender({ recovery: 'signIn' });
		await expect.element(trigger).not.toBeInTheDocument();
		await expect.element(screen.getByText(/15 minut/)).toBeVisible();
		await screen.rerender({ recovery: 'unavailable' });
		await expect.element(trigger).not.toBeInTheDocument();
		await expect.element(screen.getByText(/Reload|Načtěte/)).toBeVisible();
		await screen.rerender({ recovery: undefined });
		await expect.element(trigger).not.toBeInTheDocument();
	}
);
