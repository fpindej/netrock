import { page } from '$app/state';
import { createRawSnippet } from 'svelte';
import { render } from 'svelte/server';
import { describe, expect, it } from 'vitest';
import { ErrorState } from '#lib/components/common';
import * as m from '#lib/paraglide/messages';

describe('ErrorState', () => {
	it.each([
		[403, m.error_403_title, m.error_403_description, 'lucide-ban'],
		[404, m.error_404_title, m.error_404_description, 'lucide-search-x'],
		[429, m.error_429_title, m.error_429_description, 'lucide-timer'],
		[500, m.error_500_title, m.error_500_description, 'lucide-triangle-alert'],
		[503, m.error_503_title, m.error_503_description, 'lucide-wifi-off'],
		[418, m.error_default_title, m.error_default_description, 'lucide-circle-alert']
	])('maps %i to its content under a single h1', (status, title, description, icon) => {
		const { head, body } = render(ErrorState, { props: { status } });

		expect(body.match(/<h1\b/g)).toHaveLength(1);
		expect(body).toContain(`>${title()}</h1>`);
		expect(body).toContain(description());
		expect(body).toContain(`>${status}</p>`);
		expect(body).toContain(icon);
		expect(head).toContain(title());
	});

	it('links to the dashboard by default', () => {
		const { body } = render(ErrorState, { props: { status: 404 } });

		expect(body).toContain('href="/dashboard"');
	});

	it('offers a way out of a failing single workspace without redirecting straight back', () => {
		const { params, data } = page;
		try {
			page.params = { tenantId: 'studio' };
			page.data = { destinations: [{ tenantId: 'studio', isSingleWorkspace: true }] };
			const { body } = render(ErrorState, { props: { status: 403 } });
			expect(body).toContain('href="/dashboard?account"');
		} finally {
			page.params = params;
			page.data = data;
		}
	});

	it('replaces the dashboard link with a custom action', () => {
		const action = createRawSnippet(() => ({ render: () => '<button>Retry</button>' }));
		const { body } = render(ErrorState, { props: { status: 500, action } });

		expect(body).toContain('<button>Retry</button>');
		expect(body).not.toContain('href="/dashboard"');
	});
});
