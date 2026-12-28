import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { page } from '$app/state';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import ContentHeader from './ContentHeader.svelte';

const originalUrl = page.url;
const originalData = page.data;

function renderAt(pathname: string) {
	page.url = new URL(pathname, 'http://localhost');
	return render(ContentHeader).body;
}

describe('ContentHeader', () => {
	const originalLocale = getLocale;
	afterEach(() => {
		overwriteGetLocale(originalLocale);
		page.url = originalUrl;
		page.data = originalData;
	});

	it('renders nothing on a section page, where a trail would repeat the page title', () => {
		expect(renderAt('/admin/users')).not.toContain('<nav');
		expect(renderAt('/settings')).not.toContain('<nav');
	});

	it('links back to the section from a detail page', () => {
		const body = renderAt('/admin/users/42');
		expect(body).toContain('aria-label="Breadcrumb"');
		expect(body).toMatch(/<a[^>]*href="\/admin\/users"[^>]*><!---->Users<!----><\/a>/);
	});

	it('renders the current label before hydration and never carries it to another detail', () => {
		page.data = { adminUser: { firstName: 'Ada', lastName: 'Test' } };
		const user = renderAt('/admin/users/raw-user-id');
		expect(user).toContain('Ada Test');
		expect(user).not.toContain('raw-user-id');
		page.data = { role: { name: 'Support' } };
		const role = renderAt('/admin/roles/raw-role-id');
		expect(role).toContain('Support');
		expect(role).not.toContain('Ada Test');
		expect(role).not.toContain('raw-role-id');
	});

	it('names the breadcrumb in Czech', () => {
		overwriteGetLocale(() => 'cs');
		expect(renderAt('/admin/roles/7')).toContain('aria-label="Drobečková navigace"');
	});
});
