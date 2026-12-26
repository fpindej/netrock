import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import type { Job, JobDetail } from '#lib/types';
import JobInfoCard from './JobInfoCard.svelte';
import JobTable from './JobTable.svelte';

const job: Job = {
	id: 'cleanup',
	cron: '0 * * * *',
	lastExecution: '2026-03-15T12:00:00Z',
	lastStatus: 'Scheduled',
	lastRunOutcome: 'Retrying',
	nextRetryAt: '2026-03-15T12:00:30Z',
	isPaused: false
};

describe('JobTable', () => {
	it('shows a job whose retry is pending as failing, not as its scheduler state', () => {
		const { body } = render(JobTable, { props: { jobs: [job] } });

		expect(body).toContain('Failing');
		expect(body).not.toContain('Scheduled');
	});

	it('shows the pause next to the outcome instead of hiding a failure', () => {
		const { body } = render(JobTable, {
			props: { jobs: [{ ...job, lastRunOutcome: 'Failed', isPaused: true }] }
		});

		expect(body).toContain('Paused');
		expect(body).toContain('Failed');
	});
});

describe('JobInfoCard', () => {
	const detail: JobDetail = { ...job, executionHistory: [] };

	it('shows when the pending retry is due', () => {
		expect(render(JobInfoCard, { props: { job: detail } }).body).toContain('Next retry:');
	});

	it('shows no retry time when none is scheduled', () => {
		const { body } = render(JobInfoCard, {
			props: { job: { ...detail, lastRunOutcome: 'Succeeded', nextRetryAt: null } }
		});

		expect(body).toContain('Succeeded');
		expect(body).not.toContain('Next retry:');
	});
});
