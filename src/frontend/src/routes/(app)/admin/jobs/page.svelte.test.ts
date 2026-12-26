import { expect, it } from 'vitest';
import { render } from 'svelte/server';
import { page } from '$app/state';
import { MOCK_USER } from '../../../../test-utils';
import Page from './+page.svelte';

function filteredJobs(withRetry: boolean) {
	page.url = new URL('http://localhost/admin/jobs?outcome=failing');
	const data = {
		user: { ...MOCK_USER, permissions: ['jobs.view'] },
		jobs: [
			{ id: 'paused-job', cron: '0 * * * *', isPaused: true, lastRunOutcome: 'Failed' },
			{ id: 'healthy-job', cron: '0 * * * *', isPaused: false, lastRunOutcome: 'Succeeded' },
			...(withRetry
				? [{ id: 'waiting-job', cron: '0 * * * *', isPaused: false, lastRunOutcome: 'Retrying' }]
				: [])
		]
	};
	return render(Page, { props: { data } as never }).body;
}
it('shows only active failures with a link back to all jobs', () => {
	const html = filteredJobs(true);
	expect(html).toContain('waiting-job');
	expect(html).not.toContain('paused-job');
	expect(html).not.toContain('healthy-job');
	expect(html).toContain('Show all jobs');
});
it('keeps an exit when a retry has since succeeded', () => {
	const html = filteredJobs(false);
	expect(html).toContain('No active jobs are failing.');
	expect(html).toContain('Show all jobs');
});
