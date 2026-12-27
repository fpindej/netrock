import { browserClient } from '#lib/api/client.ts';
import { createWidgetResource, type WidgetResource } from '#lib/state';
import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
import type {
	AdminRole,
	AdminUserPage,
	UserSessions,
	AuditEventPage,
	Job,
	OAuthProviderConfig,
	User
} from '#lib/types';

/** Fetch a bounded window before grouping repeated sign-ins. */
export const HOME_LIST_ROWS = 12;

/**
 * The data behind Home. Each resource loads on first use and retries on its own, and one the user
 * lacks the permission for never sends a request. A figure and a list that show the same data
 * share one resource, so the page asks for it once.
 */
export interface DashboardResources {
	/** The user's own recent audit events. */
	myActivity: WidgetResource<AuditEventPage>;
	/** Recent audit events across all users (`audit.view`). */
	recentAudit: WidgetResource<AuditEventPage>;
	/** Every recurring job (`jobs.view`); the list is not paged. */
	jobs: WidgetResource<Job[]>;
	/** Newest users and server-side total (`platform.users.view`). */
	users: WidgetResource<AdminUserPage>;
	invitations: WidgetResource<AdminUserPage>;
	sessions: WidgetResource<UserSessions>;
	/** Every role (`platform.roles.view`); the list is not paged. */
	roles: WidgetResource<AdminRole[]>;
	/** Every OAuth provider configuration (`oauth_providers.view`); the list is not paged. */
	oauthProviders: WidgetResource<OAuthProviderConfig[]>;
}

/** Creates the Home resources for the signed-in user. */
export function createDashboardResources(user: User): DashboardResources {
	const can = (permission: string) => hasPermission(user, permission);
	const noEvents = (page: AuditEventPage) => page.items.length === 0;

	return {
		myActivity: createWidgetResource(
			() =>
				browserClient.GET('/api/users/me/audit', {
					params: { query: { pageNumber: 1, pageSize: HOME_LIST_ROWS } }
				}),
			{ allowed: true, isEmpty: noEvents }
		),
		recentAudit: createWidgetResource(
			() =>
				browserClient.GET('/api/v1/admin/audit', {
					params: { query: { pageNumber: 1, pageSize: HOME_LIST_ROWS } }
				}),
			{ allowed: can(Permissions.Audit.View), isEmpty: noEvents }
		),
		jobs: createWidgetResource(() => browserClient.GET('/api/v1/admin/jobs'), {
			allowed: can(Permissions.Jobs.View)
		}),
		sessions: createWidgetResource(() => browserClient.GET('/api/users/me/sessions'), {
			allowed: true
		}),
		users: createWidgetResource(
			() =>
				browserClient.GET('/api/v1/admin/users', {
					params: { query: { pageNumber: 1, pageSize: 4, sort: 'Newest' } }
				}),
			{ allowed: can(Permissions.Users.View) }
		),
		invitations: createWidgetResource(
			() =>
				browserClient.GET('/api/v1/admin/users', {
					params: { query: { pageNumber: 1, pageSize: 1, pendingInvitationsOnly: true } }
				}),
			{ allowed: can(Permissions.Users.View) }
		),
		roles: createWidgetResource(() => browserClient.GET('/api/v1/admin/roles'), {
			allowed: can(Permissions.Roles.View)
		}),
		oauthProviders: createWidgetResource(() => browserClient.GET('/api/v1/admin/oauth-providers'), {
			allowed: can(Permissions.OAuthProviders.View)
		})
	};
}

/**
 * A key that changes only when the data a user may read changes: their id and permissions. The
 * page recreates its resources on this key, not on the user object, because every `refreshAll`
 * (including the backend monitor's after a 502 or 503) loads a new but equal user object, and
 * recreating on that would refetch everything, possibly forever.
 */
export function getDashboardResourceKey(user: User): string {
	return `${user.id}:${[...user.permissions].sort().join(',')}`;
}
