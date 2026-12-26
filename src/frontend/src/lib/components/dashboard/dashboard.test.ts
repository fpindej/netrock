import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'svelte/server';
import { browserClient } from '#lib/api';
import {
	createDashboardResources,
	DashboardGrid,
	DashboardStats,
	formatEventTime,
	getAccountReadiness,
	getAccountSteps,
	getDashboardStats,
	getFailedJobs,
	getVisibleWidgets,
	sortJobsForTriage
} from '#lib/components/dashboard';
import { Permissions } from '#lib/utils/permissions.ts';
import type { Job, User } from '#lib/types';

function makeUser(overrides: Partial<User> = {}): User {
	return {
		id: '00000000-0000-0000-0000-000000000001',
		username: 'member@example.com',
		email: 'member@example.com',
		firstName: 'Ada',
		lastName: 'Lovelace',
		hasAvatar: false,
		roles: ['User'],
		permissions: [],
		emailConfirmed: true,
		twoFactorEnabled: false,
		linkedProviders: [],
		hasPassword: true,
		...overrides
	};
}

function job(id: string, overrides: Partial<Job> = {}): Job {
	return { id, cron: '0 * * * *', isPaused: false, ...overrides };
}

const ALL_PERMISSIONS = [
	Permissions.Users.View,
	Permissions.Roles.View,
	Permissions.Jobs.View,
	Permissions.Audit.View
];

describe('getAccountSteps', () => {
	it('puts pending steps first, security before the profile', () => {
		const user = makeUser({ emailConfirmed: false, lastName: null, twoFactorEnabled: false });

		expect(getAccountSteps(user).map((step) => [step.key, step.done])).toEqual([
			['email', false],
			['twoFactor', false],
			['profile', false],
			['password', true]
		]);
	});

	it('counts a password-less account as missing the fallback password', () => {
		const user = makeUser({ hasPassword: false, linkedProviders: ['GitHub'] });

		expect(getAccountSteps(user)[0]?.key).toBe('twoFactor');
		expect(getAccountSteps(user).find((step) => step.key === 'password')?.done).toBe(false);
	});

	it('reports readiness from the steps', () => {
		expect(getAccountReadiness(makeUser())).toEqual({ done: 3, total: 4 });
		expect(getAccountReadiness(makeUser({ twoFactorEnabled: true }))).toEqual({
			done: 4,
			total: 4
		});
	});
});

describe('permission matrix', () => {
	const cases: { name: string; permissions: string[]; widgets: string[]; stats: string[] }[] = [
		{
			name: 'member',
			permissions: [],
			widgets: ['next-steps', 'activity'],
			stats: ['readiness', 'twoFactor', 'signInMethods', 'roles']
		},
		{
			name: 'users.view only',
			permissions: [Permissions.Users.View],
			widgets: ['next-steps', 'activity', 'administration'],
			stats: ['readiness', 'users', 'twoFactor', 'signInMethods']
		},
		{
			name: 'roles.view only',
			permissions: [Permissions.Roles.View],
			widgets: ['next-steps', 'activity', 'administration'],
			stats: ['readiness', 'twoFactor', 'signInMethods', 'roles']
		},
		{
			name: 'jobs.view only',
			permissions: [Permissions.Jobs.View],
			widgets: ['next-steps', 'activity', 'jobs'],
			stats: ['readiness', 'failedJobs', 'twoFactor', 'signInMethods']
		},
		{
			name: 'audit.view only',
			permissions: [Permissions.Audit.View],
			widgets: ['next-steps', 'activity', 'audit'],
			stats: ['readiness', 'auditLastDay', 'twoFactor', 'signInMethods']
		},
		{
			name: 'every view permission',
			permissions: ALL_PERMISSIONS,
			widgets: ['next-steps', 'activity', 'administration', 'jobs', 'audit'],
			stats: ['readiness', 'users', 'failedJobs', 'auditLastDay']
		}
	];

	it.each(cases)(
		'shows the right widgets and tiles to $name',
		({ permissions, widgets, stats }) => {
			const user = makeUser({ permissions });

			expect(getVisibleWidgets(user).map((widget) => widget.id)).toEqual(widgets);
			expect(getDashboardStats(user)).toEqual(stats);
		}
	);

	it.each(cases)('renders only the visible widgets for $name', ({ permissions, widgets }) => {
		const user = makeUser({ permissions });
		const resources = createDashboardResources(user, () => new Date());

		const { body } = render(DashboardGrid, { props: { user, resources } });

		const rendered = [...body.matchAll(/data-widget="([^"]+)"/g)].map((match) => match[1]);
		expect(rendered).toEqual(widgets);
	});

	it('ignores role names: a role called Admin without permissions sees a member Home', () => {
		const user = makeUser({ roles: ['Admin', 'Superuser'], permissions: [] });

		expect(getVisibleWidgets(user).map((widget) => widget.id)).toEqual(['next-steps', 'activity']);
	});
});

describe('createDashboardResources', () => {
	let get: MockInstance<typeof browserClient.GET>;

	beforeEach(() => {
		get = vi
			.spyOn(browserClient, 'GET')
			.mockResolvedValue({ response: new Response(null, { status: 500 }) } as never);
	});

	function requestedPaths(): unknown[] {
		return get.mock.calls.map((call) => call[0]);
	}

	it('sends no admin request for a member, even when every resource is asked to load', async () => {
		const resources = createDashboardResources(makeUser(), () => new Date());

		await Promise.all(Object.values(resources).map((resource) => resource.load()));

		expect(requestedPaths()).toEqual(['/api/users/me/audit']);
		expect(resources.jobs.status).toBe('unavailable');
		expect(resources.recentAudit.status).toBe('unavailable');
		expect(resources.users.status).toBe('unavailable');
		expect(resources.roles.status).toBe('unavailable');
	});

	it('requests only the endpoints the permissions allow', async () => {
		const user = makeUser({ permissions: [Permissions.Jobs.View] });
		const resources = createDashboardResources(user, () => new Date());

		await Promise.all(Object.values(resources).map((resource) => resource.load()));

		expect(requestedPaths()).toEqual(['/api/users/me/audit', '/api/v1/admin/jobs']);
	});

	it('asks for audit events from the last 24 hours with a one-item page', async () => {
		const user = makeUser({ permissions: [Permissions.Audit.View] });
		const now = new Date('2026-12-26T12:00:00Z');
		const resources = createDashboardResources(user, () => now);

		await resources.auditLastDay.load();

		expect(get).toHaveBeenCalledWith('/api/v1/admin/audit', {
			params: { query: { from: '2026-12-25T12:00:00.000Z', pageNumber: 1, pageSize: 1 } }
		});
	});

	it('server-renders the stat row without sending any request', () => {
		const user = makeUser({ permissions: ALL_PERMISSIONS });
		const resources = createDashboardResources(user, () => new Date());

		render(DashboardStats, { props: { user, resources } });

		expect(get).not.toHaveBeenCalled();
	});
});

describe('job triage', () => {
	it('counts jobs whose last run failed, paused or not', () => {
		const jobs = [
			job('a', { lastStatus: 'Failed' }),
			job('b', { lastStatus: 'Succeeded' }),
			job('c', { lastStatus: 'Failed', isPaused: true })
		];

		expect(getFailedJobs(jobs).map((j) => j.id)).toEqual(['a', 'c']);
	});

	it('orders failed, then running, then by next run with unscheduled last', () => {
		const jobs = [
			job('later', { lastStatus: 'Succeeded', nextExecution: '2026-12-27T00:00:00Z' }),
			job('paused', { isPaused: true, nextExecution: null }),
			job('running', { lastStatus: 'Processing' }),
			job('sooner', { lastStatus: 'Succeeded', nextExecution: '2026-12-26T13:00:00Z' }),
			job('broken', { lastStatus: 'Failed' })
		];

		expect(sortJobsForTriage(jobs).map((j) => j.id)).toEqual([
			'broken',
			'running',
			'sooner',
			'later',
			'paused'
		]);
	});
});

describe('formatEventTime', () => {
	it('shows the time of day for an event from today and the date otherwise', () => {
		const now = new Date(2026, 11, 26, 15, 0);

		expect(formatEventTime(new Date(2026, 11, 26, 9, 5).toISOString(), now)).toMatch(/09:05|9:05/);
		expect(formatEventTime(new Date(2026, 11, 24, 9, 5).toISOString(), now)).toMatch(/24/);
		expect(formatEventTime(new Date(2026, 11, 24, 9, 5).toISOString(), now)).not.toMatch(/09:05/);
	});
});
