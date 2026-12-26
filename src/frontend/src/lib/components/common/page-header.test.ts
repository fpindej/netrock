import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { PageHeader } from '#lib/components/common';

const actions = createRawSnippet(() => ({ render: () => '<button>Add</button>' }));

describe('PageHeader', () => {
	it.each([
		['without actions', { title: 'Users' }],
		['with actions', { title: 'Users', actions }]
	])('renders the title as the only h1 %s', (_, props) => {
		const { body } = render(PageHeader, { props });

		expect(body.match(/<h1[^>]*>Users<\/h1>/g)).toHaveLength(1);
		expect(body).not.toContain('<h3');
	});

	it('renders the meta snippet under the title', () => {
		const meta = createRawSnippet(() => ({ render: () => '<span>Locked</span>' }));
		const { body } = render(PageHeader, { props: { title: 'Admin', meta } });

		expect(body.indexOf('<span>Locked</span>')).toBeGreaterThan(body.indexOf('</h1>'));
	});

	it('collapses the actions wrapper when a view-only page renders no actions', () => {
		const { body } = render(PageHeader, { props: { title: 'Roles', actions } });

		expect(body).toMatch(/<div class="[^"]*empty:hidden[^"]*"><button>Add<\/button>/);
	});
});
