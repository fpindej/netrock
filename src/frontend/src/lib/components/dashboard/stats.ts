import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
import type { User } from '#lib/types';

/** A stat tile in the row at the top of the dashboard. */
export type DashboardStatKey =
	'readiness' | 'users' | 'failedJobs' | 'auditLastDay' | 'twoFactor' | 'signInMethods' | 'roles';

/** Tiles in the row. Four fill one row on wide screens and a 2 x 2 block on narrow ones. */
export const DASHBOARD_STAT_LIMIT = 4;

/**
 * Every tile in priority order, with the permission it needs (none: computed from the user).
 * Operational figures outrank personal ones, so administrators and operators see their workload
 * and members see their own account. Add a tile here and render it in `DashboardStats.svelte`.
 */
const DASHBOARD_STATS: readonly { key: DashboardStatKey; permission?: string }[] = [
	{ key: 'readiness' },
	{ key: 'users', permission: Permissions.Users.View },
	{ key: 'failedJobs', permission: Permissions.Jobs.View },
	{ key: 'auditLastDay', permission: Permissions.Audit.View },
	{ key: 'twoFactor' },
	{ key: 'signInMethods' },
	{ key: 'roles' }
];

/** The tiles the user sees, in order. Visibility comes from permissions, never role names. */
export function getDashboardStats(user: User): DashboardStatKey[] {
	return DASHBOARD_STATS.filter(
		(stat) => stat.permission === undefined || hasPermission(user, stat.permission)
	)
		.slice(0, DASHBOARD_STAT_LIMIT)
		.map((stat) => stat.key);
}
