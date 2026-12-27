import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { resolve } from '$app/paths';
import { page } from '$app/state';
import type { ResolvedPathname } from '$app/types';
import type { User } from '#lib/types';
import { isNavPathActive } from './nav-active.ts';
import SidebarShell from './test-fixtures/SidebarShell.svelte';

describe('isNavPathActive', () => {
	it('matches an exact entry only on its own path', () => {
		expect(isNavPathActive('/dashboard', 'dashboard', true)).toBe(true);
		expect(isNavPathActive('/dashboard/x', 'dashboard', true)).toBe(false);
	});

	it('matches a section entry on its path and the pages below it', () => {
		expect(isNavPathActive('/admin/users', 'admin/users')).toBe(true);
		expect(isNavPathActive('/admin/users/123', 'admin/users')).toBe(true);
	});

	it('does not match a sibling path that only shares a prefix', () => {
		expect(isNavPathActive('/admin/users-archive', 'admin/users')).toBe(false);
		expect(isNavPathActive('/admin/roles', 'admin/users')).toBe(false);
	});
});

// Server-render contract: while a request is rendered, Kit's `resolve()` returns a path relative
// to the page, so the active entry must not be found by comparing hrefs with the pathname.

const ADMIN: User = {
	id: '00000000-0000-0000-0000-000000000001',
	username: 'admin@example.com',
	email: 'admin@example.com',
	hasAvatar: false,
	emailConfirmed: true,
	twoFactorEnabled: false,
	roles: ['Admin'],
	permissions: ['platform.users.view', 'platform.roles.view'],
	linkedProviders: [],
	hasPassword: true
};

const originalUrl = page.url;

/** Mirrors Kit's server `resolve()` during a request to `pathname`: `../` per nested segment. */
function serverResolve(pathname: string) {
	const prefix =
		pathname
			.split('/')
			.slice(2)
			.map(() => '..')
			.join('/') || '.';
	// Kit types its relative server output as ResolvedPathname too.
	return (id: string) => `${prefix}/${id}` as ResolvedPathname;
}

/** Server-renders the sidebar as Kit would for a request to `pathname`. */
function renderAt(pathname: string): string {
	page.url = new URL(`http://localhost${pathname}`);
	vi.mocked(resolve).mockImplementation(serverResolve(pathname));
	return render(SidebarShell, { props: { user: ADMIN } }).body;
}

/** Hrefs of every anchor marked as the current page. */
function currentPageHrefs(body: string): string[] {
	return [...body.matchAll(/<a\b[^>]*>/g)]
		.map((match) => match[0])
		.filter((tag) => tag.includes('aria-current="page"'))
		.map((tag) => /href="([^"]*)"/.exec(tag)?.[1] ?? '');
}

describe('AppSidebar server render', () => {
	afterEach(() => {
		page.url = originalUrl;
	});

	it('marks the dashboard as the current page', () => {
		const body = renderAt('/dashboard');

		expect(currentPageHrefs(body)).toEqual(['./dashboard']);
	});

	it('marks the admin entry as the current page on its detail pages', () => {
		const body = renderAt('/admin/users/123');

		expect(currentPageHrefs(body)).toEqual(['../../admin/users']);
	});

	it('keeps the relative resolve() hrefs for the links themselves', () => {
		const body = renderAt('/admin/roles');

		expect(body).toContain('href="../dashboard"');
		expect(body).toContain('href="../admin/users"');
		expect(currentPageHrefs(body)).toEqual(['../admin/roles']);
	});
});
