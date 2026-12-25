import { describe, expect, it, vi } from 'vitest';
import { adminRoutes } from '#lib/config';
import * as m from '#lib/paraglide/messages';
import { MOCK_USER, createMockLoadEvent } from '../../../test-utils';
import { load as loadJobs } from './jobs/+page.server';
import { load as loadJob } from './jobs/[jobId]/+page.server';
import { load as loadOAuthProviders } from './oauth-providers/+page.server';
import { load as loadRoles } from './roles/+page.server';
import { load as loadRole } from './roles/[id]/+page.server';
import { load as loadUsers } from './users/+page.server';
import { load as loadUser } from './users/[id]/+page.server';

const DETAIL = 'synthetic-detail-marker';
const TITLE = 'synthetic-title-marker';
const PROBLEMS = [{ title: TITLE, detail: DETAIL }, { title: TITLE }];

/** Builds a load event whose API answers every path in `bodies` and fails the rest with `problem`. */
function mockLoadEvent(status: number, problem: object, bodies: Record<string, unknown> = {}) {
	return createMockLoadEvent({
		params: { id: 'entity-id', jobId: 'entity-id' },
		parent: vi.fn().mockResolvedValue({
			user: { ...MOCK_USER, permissions: Object.values(adminRoutes).map((r) => r.permission) }
		}),
		fetch: vi.fn((request: Request) => {
			const { pathname } = new URL(request.url);
			return Promise.resolve(
				pathname in bodies
					? Response.json(bodies[pathname])
					: Response.json(
							{ ...problem, status },
							{ status, headers: { 'Content-Type': 'application/problem+json' } }
						)
			);
		})
	});
}

const LOADERS = [
	{ page: 'users', load: loadUsers, message: m.serverError_failedToLoadUsers },
	{ page: 'user detail', load: loadUser, message: m.serverError_failedToLoadUserDetails },
	{ page: 'roles', load: loadRoles, message: m.serverError_failedToLoadRoles },
	{ page: 'role detail', load: loadRole, message: m.serverError_failedToLoadRole },
	{ page: 'jobs', load: loadJobs, message: m.serverError_failedToLoadJobs },
	{ page: 'job detail', load: loadJob, message: m.serverError_failedToLoadJobDetails },
	{
		page: 'OAuth providers',
		load: loadOAuthProviders,
		message: m.serverError_failedToLoadOAuthProviders
	}
];

const PARTIAL_LOADERS = [
	{
		page: 'user detail',
		load: loadUser,
		primaryPath: '/api/v1/admin/users/entity-id',
		expected: { adminUser: { id: 'entity-id' }, assignment: null }
	},
	{
		page: 'roles',
		load: loadRoles,
		primaryPath: '/api/v1/admin/roles',
		expected: { roles: { id: 'entity-id' }, authority: null, authorityLoadFailed: true }
	},
	{
		page: 'role detail',
		load: loadRole,
		primaryPath: '/api/v1/admin/roles/entity-id',
		expected: {
			role: { id: 'entity-id' },
			roles: [],
			rolesLoadFailed: true,
			authority: null,
			permissionGroups: [],
			permissionsLoadFailed: true
		}
	}
];

describe.each(LOADERS)('admin $page load error', ({ load, message }) => {
	it.each([403, 404, 429, 500, 503])(
		'keeps status %i and carries only the localized message',
		async (status) => {
			for (const problem of PROBLEMS) {
				const event = mockLoadEvent(status, problem);
				const thrown = await Promise.resolve(load(event as never)).catch((e: unknown) => e);

				// The error body is what SvelteKit serializes into the HTML and the navigation data.
				expect(thrown).toHaveProperty('status', status);
				expect(thrown).toHaveProperty('body', { status, message: message() });
			}
		}
	);
});

describe.each(PARTIAL_LOADERS)('admin $page partial success', ({ load, primaryPath, expected }) => {
	it('returns the page data without the failed secondary response', async () => {
		vi.spyOn(console, 'warn').mockImplementation(() => {});
		for (const problem of PROBLEMS) {
			const event = mockLoadEvent(500, problem, { [primaryPath]: { id: 'entity-id' } });

			expect(await load(event as never)).toEqual(expected);
		}
	});
});
