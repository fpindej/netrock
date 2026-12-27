import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { page } from '$app/state';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import type { User } from '#lib/types';
import { MOCK_USER, buttonClassesFor } from '../../../test-utils';
import SidebarShell from './test-fixtures/SidebarShell.svelte';

const originalUrl = page.url;

function renderSidebar(permissions: string[] = [], pathname = '/dashboard') {
	page.url = new URL(pathname, 'http://localhost');
	const user: User = {
		...MOCK_USER,
		roles: [],
		permissions,
		hasAvatar: false,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true
	};
	return render(SidebarShell, { props: { user } }).body;
}

describe('AppSidebar', () => {
	const originalLocale = getLocale;
	afterEach(() => {
		overwriteGetLocale(originalLocale);
		page.url = originalUrl;
	});

	it('keeps the collapse toggle in the sidebar header as a 44px square', () => {
		const classes = buttonClassesFor(renderSidebar(), 'Toggle sidebar');
		expect(classes).toContain('size-11');
		expect(classes).toContain('group-data-[collapsible=icon]:pointer-coarse:size-11');
	});

	it('reports the desktop expansion state on the toggle', () => {
		expect(renderSidebar()).toContain('aria-expanded="true"');
	});

	it('shows no admin groups to a member', () => {
		const body = renderSidebar();
		expect(body).not.toContain('Administration');
		expect(body).not.toContain('Platform');
	});

	it('groups admin pages under their scope label', () => {
		const body = renderSidebar(['platform.users.view']);
		expect(body).toContain('Administration');
		expect(body).toMatch(/href="\/admin\/users"/);
	});

	it('marks only the current page and keeps settings and the account menu in reach', () => {
		const body = renderSidebar([], '/settings');
		expect(body.match(/aria-current="page"/g)).toHaveLength(1);
		expect(body).toMatch(/<a[^>]*href="\/settings"[^>]*aria-current="page"/);
		expect(body).toContain('<span class="sr-only">Account menu</span>');
		// The display name, not the username, labels the account row.
		expect(body).toContain('Test User');
	});

	it('names the toggle in Czech', () => {
		overwriteGetLocale(() => 'cs');
		expect(renderSidebar()).toContain('Přepnout postranní panel');
	});

	it('lists Home and Profile first, then the scoped groups, with Settings in the footer', () => {
		const body = renderSidebar([
			'platform.users.view',
			'jobs.view',
			'audit.view',
			'oauth_providers.view'
		]);
		const order = [
			'Home',
			'Profile',
			'Administration',
			'Users',
			'Platform',
			'Jobs',
			'Audit log',
			'Providers',
			'Settings'
		].map((label) => body.indexOf(`>${label}<`));
		expect(order.every((index) => index >= 0)).toBe(true);
		expect([...order].sort((a, b) => a - b)).toEqual(order);
	});

	it('marks the current page with a semibold label and accent icon, never a start bar', () => {
		const body = renderSidebar([], '/settings');
		expect(body).toContain('data-[active=true]:font-semibold');
		expect(body).toContain('data-[active=true]:[&amp;>svg]:text-primary');
		expect(body).not.toContain('before:bg-primary');
	});

	it('keeps search beside the collapse toggle and shows no keyboard hints or theme controls', () => {
		const body = renderSidebar();
		expect(body).toContain('aria-label="Open command palette"');
		expect(body).not.toContain('<kbd');
		expect(body).not.toContain('aria-label="Language"');
	});

	it('does not advertise an unavailable assistant', () => {
		expect(renderSidebar()).not.toContain('Assistant');
	});
});
