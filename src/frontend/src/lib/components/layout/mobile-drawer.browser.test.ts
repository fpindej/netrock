import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { page as browserPage, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { beforeNavigate, goto, type BeforeNavigate } from '$app/navigation';
import type { User } from '#lib/types';
import MobileShell from './test-fixtures/MobileShell.svelte';
import '../../../styles/index.css';

const user: User = {
	id: '00000000-0000-0000-0000-000000000001',
	username: 'ada@example.com',
	email: 'ada@example.com',
	firstName: 'Ada',
	lastName: 'Example',
	hasAvatar: false,
	emailConfirmed: true,
	twoFactorEnabled: false,
	roles: ['Admin'],
	permissions: ['users.view', 'roles.view', 'jobs.view', 'oauth_providers.view', 'audit.view'],
	linkedProviders: [],
	hasPassword: true
};

/** The callback AppSidebar registered with `beforeNavigate`, called as Kit would for a link. */
function navigate() {
	const callback = vi.mocked(beforeNavigate).mock.calls.at(-1)?.[0];
	if (!callback) throw new Error('AppSidebar registered no beforeNavigate callback');
	callback({ willUnload: false } as BeforeNavigate);
}

describe('mobile drawer', () => {
	beforeEach(async () => {
		await browserPage.viewport(375, 640);
	});
	afterEach(() => {
		document.body.innerHTML = '';
	});

	async function openDrawer() {
		const screen = await render(MobileShell, { user });
		const trigger = screen.getByRole('button', { name: 'Toggle sidebar' }).first();
		await trigger.click();
		const drawer = screen.getByRole('dialog', { name: 'Navigation' });
		await expect.element(drawer).toBeVisible();
		return { screen, trigger, drawer };
	}

	it('lists every section with the account at the bottom and no keyboard hints', async () => {
		const { drawer } = await openDrawer();

		await expect.element(drawer.getByRole('link', { name: 'Audit Log' })).toBeVisible();
		await expect.element(drawer.getByRole('link', { name: 'Settings' })).toBeVisible();
		await expect.element(drawer.getByRole('button', { name: /^Ada Example/ })).toBeVisible();
		for (const kbd of drawer.element().querySelectorAll('kbd')) {
			expect(getComputedStyle(kbd).display).toBe('none');
		}
	});

	it('closes on navigation and moves focus to the new page heading', async () => {
		const { drawer } = await openDrawer();

		navigate();

		await expect.element(drawer).not.toBeInTheDocument();
		await vi.waitFor(() => expect(document.activeElement?.tagName).toBe('H1'));
	});

	it('closes when the account menu navigates to Profile', async () => {
		const { screen, drawer } = await openDrawer();
		vi.mocked(goto).mockImplementation(async () => navigate());

		await drawer.getByRole('button', { name: /^Ada Example/ }).click();
		await screen.getByRole('menuitem', { name: 'Profile' }).click();

		expect(goto).toHaveBeenCalledWith('/profile');
		await expect.element(drawer).not.toBeInTheDocument();
	});

	it('returns focus to the menu button after help opened from the drawer closes', async () => {
		const { screen, trigger, drawer } = await openDrawer();

		await drawer.getByRole('button', { name: /^Ada Example/ }).click();
		await screen.getByRole('menuitem', { name: /Keyboard shortcuts/ }).click();

		const help = screen.getByRole('dialog', { name: 'Keyboard Shortcuts' });
		await expect.element(help).toBeVisible();
		await expect.element(drawer).not.toBeInTheDocument();
		await userEvent.keyboard('{Escape}');
		await expect.element(help).not.toBeInTheDocument();
		await vi.waitFor(() => expect(document.activeElement).toBe(trigger.element()));
	});
});
