import { flushSync } from 'svelte';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { page as browserPage, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { beforeNavigate, type BeforeNavigate } from '$app/navigation';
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
	permissions: [
		'platform.users.view',
		'platform.roles.view',
		'jobs.view',
		'oauth_providers.view',
		'audit.view'
	],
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

	it('includes the visible initials in the mobile account button name', async () => {
		const screen = await render(MobileShell, { user });
		await expect.element(screen.getByRole('button', { name: /^AE\s*Account menu$/ })).toBeVisible();
	});

	async function openDrawer() {
		const screen = await render(MobileShell, { user });
		const trigger = screen.getByRole('button', { name: 'Toggle sidebar' }).first();
		await trigger.click();
		const drawer = screen.getByRole('dialog', { name: 'Navigation' });
		await expect.element(drawer).toBeVisible();
		return { screen, trigger, drawer };
	}

	it.each(['ltr', 'rtl'])(
		'reverses an opening drawer from its current position (%s)',
		async (dir) => {
			const root = document.documentElement;
			const original = root.dir;
			root.dir = dir;
			try {
				const screen = await render(MobileShell, { user });
				const trigger = screen.getByRole('button', { name: 'Toggle sidebar' }).first();
				(trigger.element() as HTMLElement).click();
				const drawer = screen.getByRole('dialog', { name: 'Navigation' });
				await expect.element(drawer).toBeInTheDocument();
				const panel = drawer.element();
				const overlay = document.querySelector('[data-slot="sheet-overlay"]')!;
				const style = getComputedStyle(panel);
				expect(style.transitionDuration).toBe('0.26s');
				expect(getComputedStyle(overlay).transitionDuration).toBe(style.transitionDuration);

				// Pin both transitions to the same frame, independent of how fast CI renders.
				for (const element of [panel, overlay]) {
					const [transition] = element.getAnimations();
					if (!transition) throw new Error('Missing opening transition');
					transition.pause();
					transition.currentTime = 100;
				}
				const offset = () => {
					const rect = panel.getBoundingClientRect();
					return dir === 'ltr' ? rect.left : rect.right - document.documentElement.clientWidth;
				};
				const midway = offset();
				expect(Math.sign(midway)).toBe(dir === 'ltr' ? -1 : 1);
				expect(Math.abs(midway)).toBeLessThan(panel.getBoundingClientRect().width);
				flushSync(navigate);
				expect(panel.getAttribute('data-state')).toBe('closed');
				expect(style.transitionDuration).toBe('0.16s');
				expect(getComputedStyle(overlay).transitionDuration).toBe(style.transitionDuration);
				expect(offset()).toBeCloseTo(midway, 1);
				await expect.element(drawer).not.toBeInTheDocument();
			} finally {
				root.dir = original;
			}
		}
	);

	it('restores focus when opening the drawer without native button focus', async () => {
		const screen = await render(MobileShell, { user });
		const trigger = screen.getByRole('button', { name: 'Toggle sidebar' }).first().element();
		// DOM click reproduces WebKit pointer activation without focusing the button first.
		(trigger as HTMLElement).click();
		const drawer = screen.getByRole('dialog', { name: 'Navigation' });
		await expect.element(drawer).toBeVisible();
		await userEvent.keyboard('{Escape}');
		await expect.element(drawer).not.toBeInTheDocument();
		await vi.waitFor(() => expect(document.activeElement).toBe(trigger));
	});

	it('lists every page with Settings and the account at the bottom', async () => {
		const { drawer } = await openDrawer();

		for (const name of ['Home', 'Profile', 'Users', 'Audit log', 'Providers', 'Settings']) {
			await expect.element(drawer.getByRole('link', { name, exact: true })).toBeVisible();
		}
		await expect.element(drawer.getByRole('button', { name: /^Ada Example/ })).toBeVisible();
		expect(drawer.element().querySelectorAll('kbd')).toHaveLength(0);
	});

	it('closes on navigation and moves focus to the new page heading', async () => {
		const { drawer } = await openDrawer();

		navigate();

		await expect.element(drawer).not.toBeInTheDocument();
		await vi.waitFor(() => expect(document.activeElement?.tagName).toBe('H1'));
	});

	it('keeps language, theme, shortcuts and Logout in the account menu', async () => {
		const { screen, drawer } = await openDrawer();

		await drawer.getByRole('button', { name: /^Ada Example/ }).click();

		const menu = screen.getByRole('menu');
		await expect.element(menu.getByText('ada@example.com')).toBeVisible();
		for (const name of [/^Language/, /^Theme/, /^Keyboard shortcuts/, /^Logout/]) {
			await expect.element(menu.getByRole('menuitem', { name })).toBeVisible();
		}
	});

	it('returns focus to the menu button after help opened from the drawer closes', async () => {
		const { screen, trigger, drawer } = await openDrawer();

		await drawer.getByRole('button', { name: /^Ada Example/ }).click();
		await screen.getByRole('menuitem', { name: /Keyboard shortcuts/ }).click();

		const help = screen.getByRole('dialog', { name: 'Keyboard Shortcuts' });
		await expect.element(help).toBeVisible();
		expect(getComputedStyle(help.element()).transitionDuration).toBe('0.26s');
		await expect.element(drawer).not.toBeInTheDocument();
		await userEvent.keyboard('{Escape}');
		await expect.element(help).not.toBeInTheDocument();
		await vi.waitFor(() => expect(document.activeElement).toBe(trigger.element()));
	});
});

describe('desktop sidebar', () => {
	it('aligns the account name with Settings and centers the avatar under the icon', async () => {
		await browserPage.viewport(1440, 900);
		const screen = await render(MobileShell, { user });
		for (const slot of ['sidebar-gap', 'sidebar-container']) {
			const element = document.querySelector(`[data-slot="${slot}"]`)!;
			expect(getComputedStyle(element).transitionDuration).toBe('0.28s');
		}
		const settings = screen.getByRole('link', { name: 'Settings', exact: true }).element();
		const account = screen.getByRole('button', { name: /^Ada Example/ }).element();
		const textStart = (container: Element, text: string) => {
			const label = Array.from(container.querySelectorAll('span')).find(
				(node) => node.textContent === text
			);
			if (!label) throw new Error('Missing label ' + text);
			return label.getBoundingClientRect().left;
		};
		expect(textStart(account, 'Ada Example')).toBeCloseTo(textStart(settings, 'Settings'), 0);
		const center = (el: Element | null) => {
			if (!el) throw new Error('Missing sidebar icon');
			const rect = el.getBoundingClientRect();
			return rect.left + rect.width / 2;
		};
		expect(center(account.querySelector('[data-avatar-root]'))).toBeCloseTo(
			center(settings.querySelector('svg')),
			0
		);
	});
});
