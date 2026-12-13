import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { buttonClassesFor, MOCK_USER } from '../../../../test-utils';
import Page from './+page.svelte';

describe('admin users page', () => {
	it('renders Invite at least 44px tall, like Create Role on the roles page', () => {
		const data = {
			user: {
				...MOCK_USER,
				roles: [...MOCK_USER.roles],
				permissions: ['users.view', 'users.manage']
			},
			users: { items: [], totalCount: 0, pageNumber: 1, pageSize: 10, totalPages: 0 },
			search: ''
		};
		const { body } = render(Page, { props: { data } as never });
		expect(buttonClassesFor(body, 'Invite User')).toContain('min-h-11');
	});
});
