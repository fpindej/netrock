import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { buttonClassesFor } from '../../../test-utils';
import ContentHeader from './ContentHeader.svelte';

function renderHeader(isMobile = false) {
	const sidebarState = { isMobile, open: true, openMobile: false };
	return render(ContentHeader, {
		context: new Map([[Symbol.for('scn-sidebar'), sidebarState]])
	}).body;
}

describe('ContentHeader', () => {
	const originalLocale = getLocale;
	afterEach(() => overwriteGetLocale(originalLocale));

	it('renders the sidebar toggle as a 44px square on every pointer', () => {
		const classes = buttonClassesFor(renderHeader(), 'Toggle sidebar');
		expect(classes).toContain('size-11');
		expect(classes).not.toContain('size-7');
	});

	it('uses the mobile and desktop expansion states independently', () => {
		expect(renderHeader(true)).toContain('aria-expanded="false"');
		expect(renderHeader(false)).toContain('aria-expanded="true"');
	});

	it('names the sidebar toggle and breadcrumb in Czech', () => {
		overwriteGetLocale(() => 'cs');
		const body = renderHeader();
		expect(body).toContain('Přepnout postranní panel');
		expect(body).toContain('aria-label="Drobečková navigace"');
	});
});
