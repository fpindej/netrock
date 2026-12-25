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
});
