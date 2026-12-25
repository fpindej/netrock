import { expect, it } from 'vitest';
import { render } from 'svelte/server';
import { MOCK_USER } from '../../../../../test-utils';
import Page from './+page.svelte';

it('names the job in the only page heading', () => {
	const data = {
		user: { ...MOCK_USER, permissions: ['jobs.view'] },
		job: { id: 'cleanup', cron: '0 * * * *', isPaused: false, executionHistory: [] }
	};
	const { body } = render(Page, { props: { data } as never });

	expect(body.match(/<h1\b/g)).toHaveLength(1);
	expect(body).toMatch(/<h1[^>]*>cleanup<\/h1>/);
});
