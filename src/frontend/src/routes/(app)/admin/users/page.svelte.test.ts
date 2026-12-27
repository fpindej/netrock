import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { buttonClassesFor, MOCK_USER } from '../../../../test-utils';
import Page from './+page.svelte';

function renderPage(permissions: string[], pending = false, search = '') {
	const data = {
		user: { ...MOCK_USER, roles: [...MOCK_USER.roles], permissions },
		users: { items: [], totalCount: 0, pageNumber: 1, pageSize: 10, totalPages: 0 },
		pending,
		search
	};
	return render(Page, { props: { data } as never }).body;
}

describe('admin users page', () => {
	it('retains the search when leaving pending invitations', () => {
		const body = renderPage(['platform.users.view'], true, 'Sam Lee');
		expect(body).toContain('0 pending invitations');
		expect(body).toContain('Show all users');
		expect(body).toContain('href="/admin/users?search=Sam+Lee"');
	});

	it('withholds invitations without platform.users.manage', () => {
		expect(renderPage(['platform.users.view'])).not.toContain('Invite User');
	});

	it('renders Invite at least 44px tall, like Create Role on the roles page', () => {
		const body = renderPage(['platform.users.view', 'platform.users.manage']);
		expect(buttonClassesFor(body, 'Invite User')).toContain('min-h-11');
	});

	it('renders the search box 44px tall', () => {
		const input = /<input[^>]*type="search"[^>]*>/.exec(renderPage(['platform.users.view']))?.[0];
		const classes = /class="([^"]*)"/.exec(input ?? '')?.[1]?.split(/\s+/);
		expect(classes).toContain('h-11');
		expect(classes).not.toContain('h-9');
	});
});
