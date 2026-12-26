import { describe, expect, it } from 'vitest';
import { groupActivity, jobFailures, upcomingJobs } from './overview';
const now = new Date(2026, 1, 1, 12);
const signIn = { id: 'a', action: 'LoginSuccess', userId: 'one', createdAt: now.toISOString() };
describe('Home activity', () => {
	it('groups adjacent sign-ins and retains each individual timestamp', () => {
		const previous = new Date(2026, 1, 1, 11).toISOString();
		const groups = groupActivity([signIn, { ...signIn, id: 'b', createdAt: previous }]);
		expect(groups).toEqual([{ event: signIn, times: [signIn.createdAt, previous] }]);
	});
	it('keeps actors, days and intervening events distinct', () => {
		for (const next of [
			{ userId: 'two' },
			{ action: 'LoginFailure' },
			{ createdAt: new Date(2026, 0, 31, 23).toISOString() }
		]) {
			expect(
				groupActivity([signIn, { ...signIn, ...next, id: 'b' }, { ...signIn, id: 'c' }])
			).toHaveLength(3);
		}
		const anonymous = { ...signIn, userId: null };
		expect(groupActivity([anonymous, { ...anonymous, id: 'b' }])).toHaveLength(2);
	});
	it('orders only future, scheduled runs without mutating the API result', () => {
		const jobs = [4, 3, 2, 1, 0, -1].map((hour) => ({
			id: String(hour),
			cron: '',
			isPaused: hour === 2,
			lastRunOutcome: 'NeverRun' as const,
			nextExecution: new Date(2026, 1, 1, 12 + hour).toISOString()
		}));
		expect(upcomingJobs(jobs, now).map((job) => job.id)).toEqual(['1', '3', '4']);
		expect(jobs[0]?.id).toBe('4');
	});
});

describe('jobFailures', () => {
	const failed = { id: 'cleanup', lastRunOutcome: 'Failed', isPaused: false } as const;
	it('links one active failure directly to its job', () => {
		expect(jobFailures([failed, { ...failed, id: 'other', isPaused: true }])).toMatchObject({
			count: 1,
			path: 'admin/jobs/cleanup'
		});
	});
	it('links retries and failures to the same filtered list', () => {
		expect(
			jobFailures([failed, { ...failed, id: 'other', lastRunOutcome: 'Retrying' }])
		).toMatchObject({ count: 2, path: 'admin/jobs?outcome=failing' });
	});
	it('distinguishes missing outcomes from zero failures', () => {
		expect(jobFailures([{ ...failed, lastRunOutcome: 'Unknown' }]).incomplete).toBe(true);
		expect(jobFailures([]).incomplete).toBe(false);
	});
});
