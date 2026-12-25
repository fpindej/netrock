import type { AfterNavigate } from '$app/navigation';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { focusPage, shouldFocusPage } from './navigation-focus';

function navigation(from: string | null, to: string | null, type: AfterNavigate['type'] = 'link') {
	const target = (path: string | null) =>
		path === null
			? null
			: {
					params: {},
					route: { id: null },
					url: new URL(path, 'http://localhost'),
					scroll: null
				};
	return { type, from: target(from), to: target(to) } as Parameters<typeof shouldFocusPage>[0];
}

describe('shouldFocusPage', () => {
	it.each(['link', 'goto', 'popstate'] as const)('moves focus on a %s to another page', (type) => {
		expect(shouldFocusPage(navigation('/dashboard', '/settings', type))).toBe(true);
	});

	it.each([
		['the first load', navigation(null, '/settings', 'enter')],
		['leaving the app', navigation('/settings', null)],
		['a hash on the same page', navigation('/settings', '/settings#newPassword')],
		['a hash on another page', navigation('/dashboard', '/settings#newPassword')],
		['removing a hash', navigation('/settings#newPassword', '/settings', 'popstate')],
		['a query change', navigation('/admin/users', '/admin/users?search=a', 'goto')]
	])('keeps focus on %s', (_, value) => {
		expect(shouldFocusPage(value)).toBe(false);
	});
});

describe('focusPage', () => {
	afterEach(() => vi.unstubAllGlobals());

	const element = () => ({ tabIndex: 0, focus: vi.fn() });

	it('focuses the page heading without scrolling', () => {
		const heading = element();
		const main = { ...element(), querySelector: () => heading };
		vi.stubGlobal('document', { getElementById: () => main });

		focusPage();

		expect(heading.tabIndex).toBe(-1);
		expect(heading.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
		expect(main.focus).not.toHaveBeenCalled();
	});

	it('focuses the content container when the page has no heading', () => {
		const main = { ...element(), querySelector: () => null };
		vi.stubGlobal('document', { getElementById: () => main });

		focusPage();

		expect(main.focus).toHaveBeenCalledExactlyOnceWith({ preventScroll: true });
	});
});
