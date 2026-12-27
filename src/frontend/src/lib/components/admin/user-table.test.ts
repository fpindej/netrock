import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { textOf } from '../../../test-utils';
import type { AdminUser } from '#lib/types';
import MaskedUserTable from './test-fixtures/MaskedUserTable.svelte';
import UserTable from './UserTable.svelte';

const JANE: AdminUser = {
	id: 'jane',
	username: 'jane@example.com',
	email: 'jane@example.com',
	firstName: 'Jane',
	lastName: 'Doe',
	hasAvatar: false,
	emailConfirmed: true,
	lockoutEnabled: false,
	accessFailedCount: 0,
	isLockedOut: true,
	requiresOperatorRecovery: false,
	twoFactorEnabled: false,
	roles: ['User']
};

const MASKED: AdminUser = {
	...JANE,
	id: 'masked',
	username: 'm***@e***.com',
	email: 'e***@e***.com',
	firstName: null,
	lastName: null
};

function linksIn(html: string) {
	return [...html.matchAll(/<a\b([^>]*)>([\s\S]*?)<\/a>/g)].map(
		([, attributes = '', content = '']) => ({
			attributes,
			content,
			href: /href="([^"]*)"/.exec(attributes)?.[1],
			text: textOf(content)
		})
	);
}

describe('UserTable', () => {
	it('names one mobile and one desktop link per user after the user', () => {
		const { body } = render(UserTable, { props: { users: [JANE, MASKED] } });
		const links = linksIn(body).map(({ href, text }) => ({ href, text }));
		const expected = [
			{ href: '/admin/users/jane', text: 'Jane Doe' },
			{ href: '/admin/users/masked', text: 'm***@e***.com' }
		];

		expect(links).toEqual([...expected, ...expected]);
	});

	it('keeps native row semantics with the link in the name cell', () => {
		const { body } = render(UserTable, { props: { users: [JANE] } });
		const tbody = body.slice(body.indexOf('<tbody'));
		const row = /<tr((?:\s[\w-]+="[^"]*")*)>[\s\S]*?<td[^>]*>([\s\S]*?)<\/td>/.exec(tbody);

		expect(row?.[1]).toContain('data-slot="table-row"');
		expect(row?.[1]).not.toMatch(/\s(?:role|tabindex|aria-label)=/);
		expect(linksIn(row?.[2] ?? '')).toHaveLength(1);
	});

	it('stretches each link over its positioned row and shows keyboard focus on it', () => {
		const { body } = render(UserTable, { props: { users: [JANE] } });

		expect(body).toMatch(/<tbody[\s\S]*?<tr[^>]*class="[^"]*\brelative\b/);
		for (const { attributes } of linksIn(body)) {
			expect(attributes).toContain('after:inset-0');
			expect(attributes).toContain('focus-visible:after:ring-2');
			expect(attributes).not.toContain('tabindex');
		}
	});

	it('shows the email once per layout when there is no personal name', () => {
		const user = { ...JANE, firstName: null, lastName: null };
		const { body } = render(UserTable, { props: { users: [user] } });
		expect(textOf(body).split(user.email)).toHaveLength(3);
	});

	it('keeps the masked email outside the link and italic', () => {
		const { body } = render(MaskedUserTable, { props: { users: [MASKED] } });

		for (const { attributes, content } of linksIn(body)) {
			expect(`${attributes}${content}`).not.toContain(MASKED.email);
		}
		expect(body.match(/class="[^"]*\bitalic\b[^"]*"[^>]*>e\*\*\*@e\*\*\*\.com</g)).toHaveLength(2);
	});
});
