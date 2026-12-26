import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { page } from '$app/state';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import ContentHeader from './ContentHeader.svelte';

const originalUrl = page.url;

function renderAt(pathname: string) {
	page.url = new URL(pathname, 'http://localhost');
	return render(ContentHeader).body;
}

describe('ContentHeader', () => {
	const originalLocale = getLocale;
	afterEach(() => {
		overwriteGetLocale(originalLocale);
		page.url = originalUrl;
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

	it('names the breadcrumb in Czech', () => {
		overwriteGetLocale(() => 'cs');
		expect(renderAt('/admin/roles/7')).toContain('aria-label="Drobečková navigace"');
	});
});
