import { browserClient } from '#lib/api/client.ts';
import { createWidgetResource, type WidgetResource } from '#lib/state';
import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
import type { AdminRole, AuditEventPage, Job, User } from '#lib/types';

/** Events listed by the activity and audit widgets. */
export const DASHBOARD_EVENT_COUNT = 5;

const DAY_MS = 24 * 60 * 60 * 1000;

/**
 * The data behind the dashboard widgets. Each resource loads on first use and retries on its own,
 * and one the user lacks the permission for never sends a request. Widgets that show the same data
 * (a stat tile and its widget) share one resource, so the page asks for it once.
 */
export interface DashboardResources {
	/** The user's own recent audit events. */
	myActivity: WidgetResource<AuditEventPage>;
	/** Recent audit events across all users (`audit.view`). */
	recentAudit: WidgetResource<AuditEventPage>;
	/** Audit events of the last 24 hours, for their server-side total (`audit.view`). */
	auditLastDay: WidgetResource<AuditEventPage>;
	/** Every recurring job (`jobs.view`); the list is not paged. */
	jobs: WidgetResource<Job[]>;
	/** Users, for their server-side total (`users.view`). */
	users: WidgetResource<{ totalCount: number }>;
	/** Every role (`roles.view`); the list is not paged. */
	roles: WidgetResource<AdminRole[]>;
}

/** Creates the dashboard resources for the signed-in user. `now` sets the 24-hour window. */
export function createDashboardResources(user: User, now: () => Date): DashboardResources {
	const can = (permission: string) => hasPermission(user, permission);
	const noEvents = (page: AuditEventPage) => page.items.length === 0;

	return {
		myActivity: createWidgetResource(
			() =>
				browserClient.GET('/api/users/me/audit', {
					params: { query: { pageNumber: 1, pageSize: DASHBOARD_EVENT_COUNT } }
				}),
			{ allowed: true, isEmpty: noEvents }
		),
		recentAudit: createWidgetResource(
			() =>
				browserClient.GET('/api/v1/admin/audit', {
					params: { query: { pageNumber: 1, pageSize: DASHBOARD_EVENT_COUNT } }
				}),
			{ allowed: can(Permissions.Audit.View), isEmpty: noEvents }
		),
		auditLastDay: createWidgetResource(
			() =>
				browserClient.GET('/api/v1/admin/audit', {
					params: {
						query: {
							from: new Date(now().getTime() - DAY_MS).toISOString(),
							pageNumber: 1,
							pageSize: 1
						}
					}
				}),
			{ allowed: can(Permissions.Audit.View) }
		),
		jobs: createWidgetResource(() => browserClient.GET('/api/v1/admin/jobs'), {
			allowed: can(Permissions.Jobs.View),
			isEmpty: (jobs) => jobs.length === 0
		}),
		users: createWidgetResource(
			() =>
				browserClient.GET('/api/v1/admin/users', {
					params: { query: { pageNumber: 1, pageSize: 1 } }
				}),
			{ allowed: can(Permissions.Users.View) }
		),
		roles: createWidgetResource(() => browserClient.GET('/api/v1/admin/roles'), {
			allowed: can(Permissions.Roles.View),
			isEmpty: (roles) => roles.length === 0
		})
	};
}

/** Jobs whose most recent run failed. Paused jobs count by their last outcome too. */
export function getFailedJobs(jobs: readonly Job[]): Job[] {
	return jobs.filter((job) => job.lastStatus === 'Failed');
}

/**
 * Jobs in triage order: failed first, then running, then the rest by their next run (paused and
 * unscheduled jobs last), ties by id so the order is stable.
 */
export function sortJobsForTriage(jobs: readonly Job[]): Job[] {
	const rank = (job: Job) =>
		job.lastStatus === 'Failed' ? 0 : job.lastStatus === 'Processing' ? 1 : 2;
	const next = (job: Job) =>
		job.nextExecution ? new Date(job.nextExecution).getTime() : Number.POSITIVE_INFINITY;
	return [...jobs].sort(
		(a, b) => rank(a) - rank(b) || next(a) - next(b) || a.id.localeCompare(b.id)
	);
}
