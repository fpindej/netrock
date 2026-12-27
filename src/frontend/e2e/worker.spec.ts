import { environment } from './support/environment.ts';
import { readJson } from './support/http.ts';
import { expect, test } from './support/test.ts';

// Never run retention or change a schedule on an existing installation.
if (process.env.E2E_DISPOSABLE_WORKSPACE === '1') {
	test('the restricted worker runs retention after an operator pauses and resumes it', async ({
		request
	}) => {
		const { email, password } = environment.superuser;
		const response = await request.post('/api/auth/login', { data: { username: email, password } });
		const { accessToken } = await readJson<{ accessToken: string }>(response, 'operator sign-in');
		const headers = { authorization: `Bearer ${accessToken}` };
		const job = '/api/v1/admin/jobs/assistant-history-cleanup';
		const status = async () =>
			readJson<{
				isPaused: boolean;
				executionHistory: { jobId: string; status: string }[];
			}>(await request.get(job, { headers }), 'read retention job');
		const change = async (action: string) => {
			const result = await request.post(`${job}/${action}`, { headers });
			expect(result.status(), action).toBe(204);
		};

		await change('pause');
		expect((await status()).isPaused).toBe(true);
		await change('resume');
		const before = await status();
		expect(before.isPaused).toBe(false);
		const previous = new Set(before.executionHistory.map((run) => run.jobId));
		await change('trigger');
		await expect
			.poll(
				async () => {
					const { executionHistory } = await status();
					return executionHistory.find((run) => !previous.has(run.jobId))?.status;
				},
				{ timeout: 45_000, intervals: [500, 1000, 2000] }
			)
			.toBe('Succeeded');
	});
}
