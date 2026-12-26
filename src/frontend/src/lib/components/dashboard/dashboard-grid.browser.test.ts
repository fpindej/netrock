import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { createDashboardResources, DashboardGrid } from '#lib/components/dashboard';
import { Permissions } from '#lib/utils/permissions.ts';
import type { User } from '#lib/types';

const operator: User = {
	id: '00000000-0000-0000-0000-000000000002',
	username: 'operator@example.com',
	email: 'operator@example.com',
	firstName: 'Grace',
	lastName: 'Hopper',
	hasAvatar: false,
	roles: ['Operator'],
	permissions: [Permissions.Jobs.View, Permissions.Audit.View],
	emailConfirmed: true,
	twoFactorEnabled: true,
	linkedProviders: [],
	hasPassword: true
};

const eventPage = (action: string) => ({
	items: [{ id: action, action, createdAt: '2026-12-26T10:00:00Z' }],
	totalCount: 1,
	pageNumber: 1,
	pageSize: 5,
	totalPages: 1,
	hasPreviousPage: false,
	hasNextPage: false
});

function result(status: number, data?: unknown) {
	return { response: new Response(null, { status }), data } as never;
}

describe('DashboardGrid', () => {
	let get: MockInstance<typeof browserClient.GET>;
	let jobsCalls = 0;

	beforeEach(() => {
		jobsCalls = 0;
		get = vi.spyOn(browserClient, 'GET').mockImplementation((path: string) => {
			switch (path) {
				case '/api/v1/admin/jobs':
					jobsCalls++;
					// The first request fails, the retry succeeds
					return Promise.resolve(
						jobsCalls === 1
							? result(500)
							: result(200, [
									{
										id: 'expired-token-cleanup',
										cron: '0 * * * *',
										isPaused: false,
										lastStatus: 'Failed'
									}
								])
					);
				case '/api/v1/admin/audit':
					return Promise.resolve(result(200, eventPage('AdminTriggerJob')));
				case '/api/users/me/audit':
					return Promise.resolve(result(200, eventPage('LoginSuccess')));
				default:
					return Promise.reject(new Error(`Unexpected GET ${path}`));
			}
		}) as never;
	});

	it('retries a failed widget on its own while the others keep their data', async () => {
		const resources = createDashboardResources(operator, () => new Date());
		const screen = await render(DashboardGrid, { user: operator, resources });

		await expect.element(screen.getByText('This section could not be loaded.')).toBeVisible();
		await expect.element(screen.getByText('Job triggered')).toBeVisible();
		await expect.element(screen.getByText('Signed in')).toBeVisible();
		const callsBeforeRetry = get.mock.calls.length;

		await screen.getByRole('button', { name: 'Try again' }).click();

		await expect.element(screen.getByText('1 job failed on its last run')).toBeVisible();
		const retried = get.mock.calls.slice(callsBeforeRetry).map((call) => call[0]);
		expect(retried).toEqual(['/api/v1/admin/jobs']);
		await expect.element(screen.getByText('Job triggered')).toBeVisible();
	});

	it('never requests user or role data without those permissions', async () => {
		const resources = createDashboardResources(operator, () => new Date());
		const screen = await render(DashboardGrid, { user: operator, resources });

		await expect.element(screen.getByText('Signed in')).toBeVisible();

		const paths = get.mock.calls.map((call) => call[0]);
		expect(paths).not.toContain('/api/v1/admin/users');
		expect(paths).not.toContain('/api/v1/admin/roles');
		expect(screen.getByRole('heading', { name: 'Administration' }).elements()).toHaveLength(0);
	});
});
