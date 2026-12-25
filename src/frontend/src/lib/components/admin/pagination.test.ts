import { afterEach, describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import Pagination from './Pagination.svelte';

const originalGetLocale = getLocale;

function renderLayouts(pageNumber: number, totalPages = 8) {
	const { body } = render(Pagination, {
		props: { pageNumber, totalPages, onPageChange: () => {} }
	});
	const navs = body.match(/<nav[\s\S]*?<\/nav>|<div[^>]*role="navigation"[\s\S]*?<\/div>/g) ?? [];
	return { body, compact: navs[0] ?? '', full: navs[1] ?? '', count: navs.length };
}

function buttons(markup: string): string[] {
	return markup.match(/<button(?:"[^"]*"|[^>"])*>/g) ?? [];
}

function buttonLabelled(markup: string, label: string): string {
	return buttons(markup).find((tag) => tag.includes(`aria-label="${label}"`)) ?? '';
}

describe('admin Pagination with eight pages', () => {
	afterEach(() => overwriteGetLocale(originalGetLocale));

	it.each([
		[1, true, false],
		[4, false, false],
		[8, false, true]
	])('marks page %i and disables only the unavailable direction', (page, atStart, atEnd) => {
		const { compact, full } = renderLayouts(page);

		expect(compact).toMatch(new RegExp(`aria-current="page"[^>]*>(<!--.*?-->)*Page ${page} of 8`));
		const current = buttons(full).filter((tag) => tag.includes('aria-current="page"'));
		expect(current).toHaveLength(1);
		expect(current[0]).toContain(`data-value="${page}"`);

		for (const layout of [compact, full]) {
			const previous = buttonLabelled(layout, 'Go to previous page');
			const next = buttonLabelled(layout, 'Go to next page');
			expect(previous).not.toBe('');
			expect(next).not.toBe('');
			expect(previous.includes(' disabled=""')).toBe(atStart);
			expect(next.includes(' disabled=""')).toBe(atEnd);
		}
	});

	it('keeps page links out of the compact root, where hidden ones would stall arrow keys', () => {
		const { compact, full, count } = renderLayouts(4);

		expect(count).toBe(2);
		expect(buttons(compact)).toHaveLength(2);
		expect(compact).not.toContain('data-pagination-page');
		expect(full).toContain('data-pagination-page');
		expect(compact).toMatch(/class="[^"]*@xl:hidden/);
		expect(full).toMatch(/class="[^"]*\bhidden\b[^"]*@xl:flex/);
	});

	it('renders every control at least 44px tall', () => {
		const tags = buttons(renderLayouts(4).body);

		expect(tags).toHaveLength(9);
		for (const tag of tags) expect(tag).toMatch(/class="[^"]*\b(size-11|min-h-11)\b/);
	});

	it('is localized in Czech', () => {
		overwriteGetLocale(() => 'cs');
		const { body, compact } = renderLayouts(4);

		expect(compact).toContain('Strana 4 z 8');
		expect(buttonLabelled(compact, 'Přejít na předchozí stránku')).not.toBe('');
		expect(body).toContain('Předchozí');
		expect(buttonLabelled(body, 'Strana 4')).not.toBe('');
		expect(body).not.toMatch(/Previous|Next|Go to|Page \d/);
	});

	it('renders nothing for a single page', () => {
		expect(renderLayouts(1, 1).body).not.toContain('<button');
	});
});
