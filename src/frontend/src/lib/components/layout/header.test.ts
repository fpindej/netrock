import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { MOCK_USER, buttonClassesFor } from '../../../test-utils';
import Header from './Header.svelte';

function renderHeader(isMobile: boolean, openMobile = false) {
	const sidebarState = { isMobile, open: true, openMobile };
	const user = {
		...MOCK_USER,
		roles: [],
		permissions: [],
		hasAvatar: false,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true
	};
	return render(Header, {
		props: { user },
		context: new Map([[Symbol.for('scn-sidebar'), sidebarState]])
	}).body;
}

describe('Header', () => {
	it('reports the mobile drawer state, not the desktop sidebar state', () => {
		expect(renderHeader(true)).toContain('aria-expanded="false"');
		expect(renderHeader(true, true)).toContain('aria-expanded="true"');
	});

	it('renders the drawer toggle as a 44px square', () => {
		expect(buttonClassesFor(renderHeader(true), 'Toggle sidebar')).toContain('size-11');
	});

	it('keeps to the toggle, search and account, with language and theme left to the drawer', () => {
		const body = renderHeader(true);
		expect(body).toContain('aria-label="Open command palette"');
		expect(body).toContain('<span class="sr-only">Account menu</span>');
		expect(body).not.toContain('aria-label="Language"');
	});
});
