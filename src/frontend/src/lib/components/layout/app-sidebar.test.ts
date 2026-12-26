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
		const body = renderSidebar(['users.view']);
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

	it('marks the current page with a start bar that also shows in the collapsed rail', () => {
		const body = renderSidebar([], '/settings');
		expect(body).toContain('data-[active=true]:before:bg-primary');
		expect(body).toContain('data-[active=true]:before:start-0');
	});

	it('hides keyboard hints in the drawer and on a coarse pointer', () => {
		const kbd = /<kbd class="([^"]*)"/.exec(renderSidebar());
		expect(kbd?.[1]).toContain('in-data-[mobile=true]:hidden');
		expect(kbd?.[1]).toContain('pointer-coarse:hidden');
	});

	it('keeps language and theme out of the collapsed rail', () => {
		expect(renderSidebar()).toMatch(
			/class="flex shrink-0 items-center group-data-\[collapsible=icon\]:hidden"/
		);
	});
});
