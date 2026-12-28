/**
 * Tests for the (app) layout server guard - the auth boundary for protected routes.
 *
 * These cover the server-side load function only. The client-side behavior
 * (toast + URL cleanup in login/+page.svelte) is inside an `onMount` callback
 * whose logic is a trivial conditional - verifying it would test Svelte's
 * lifecycle rather than application logic. If component testing infrastructure
 * (e.g. @testing-library/svelte) is added later, a smoke test for the toast
 * would be a reasonable addition.
 *
 * Note: hadSession is determined by the root layout (reads the cookie before
 * getUser can mutate it) and passed down via parent(). These tests verify
 * that the (app) layout correctly uses it for redirect decisions.
 */
import { describe, expect, it, vi } from 'vitest';
import { isHttpError, isRedirect } from '@sveltejs/kit';
import { load } from './+layout.server';
import { MOCK_USER, createMockLoadEvent } from '../../test-utils';

type LoadEvent = Parameters<typeof load>[0];

/** Builds a complete mock SvelteKit load event for the (app) layout. */
function mockLoadEvent(
	overrides: {
		user?: typeof MOCK_USER | null;
		backendError?: 'backend_unavailable' | null;
		hadSession?: boolean;
	} = {}
) {
	const { user = null, backendError = null, hadSession = false } = overrides;

	return createMockLoadEvent({
		route: { id: '/(app)' },
		parent: vi.fn().mockResolvedValue({ user, backendError, hadSession })
	}) as LoadEvent;
}

/** Asserts that a load function throws a SvelteKit redirect. */
async function expectRedirect(fn: () => ReturnType<typeof load>, status: number, location: string) {
	try {
		await fn();
		expect.fail('Expected redirect to be thrown');
	} catch (e) {
		expect(isRedirect(e)).toBe(true);
		if (isRedirect(e)) {
			expect(e.status).toBe(status);
			expect(e.location).toBe(location);
		}
	}
}

describe('(app) layout server load', () => {
	// ── Authenticated ───────────────────────────────────────────────

	it('authenticated user - returns user data with sidebar state', async () => {
		const result = await load(mockLoadEvent({ user: MOCK_USER }));
		expect(result).toEqual({
			user: MOCK_USER,
			sidebarOpen: true,
			assistantAvailable: false,
			destinations: null
		});
	});

	it.each([
		[true, 200, true],
		[true, 403, false],
		[false, 200, false],
		[undefined, 200, false]
	])(
		'checks single mode (%s) and live access (%s) before selecting a destination',
		async (isSingleWorkspace, status, enter) => {
			const tenantId = '00000000-0000-0000-0000-00000000000a';
			const destination = { tenantId, name: 'Studio', isSingleWorkspace };
			const authority = {
				tenantId,
				name: 'Studio',
				membershipId: '00000000-0000-0000-0000-00000000000b',
				isOwner: false,
				canManageMembers: false,
				permissions: []
			};
			const fetch = vi.fn(async (input: RequestInfo | URL) => {
				if (new Request(input).url.endsWith('/account/workspaces'))
					return Response.json([destination]);
				return Response.json(authority, { status });
			});
			const result = await load(
				createMockLoadEvent({ fetch, parent: async () => ({ user: MOCK_USER }) }) as LoadEvent
			);
			expect(result?.singleWorkspace).toEqual(enter ? authority : undefined);
			expect(fetch).toHaveBeenCalledTimes(isSingleWorkspace ? 2 : 1);
		}
	);

	it('checks selectors without tracking the account URL as a layout dependency', async () => {
		const tenantId = '00000000-0000-0000-0000-00000000000a';
		const fetch = vi.fn(async () =>
			Response.json([{ tenantId, name: 'Studio', isSingleWorkspace: true }])
		);
		const url = new URL('http://localhost/dashboard?tenantId=other');
		const untrack = vi.fn(<T>(fn: () => T) => fn());
		const result = await load(
			createMockLoadEvent({
				url,
				fetch,
				untrack,
				parent: async () => ({ user: MOCK_USER })
			}) as LoadEvent
		);
		expect(untrack).toHaveBeenCalledOnce();
		expect(fetch).toHaveBeenCalledOnce();
		expect(result?.singleWorkspace).toBeUndefined();
	});

	it('keeps the picker account-scoped and suppresses global assistant requests in a workspace', async () => {
		const tenantId = '00000000-0000-0000-0000-00000000000a';
		const entries = [{ tenantId, name: 'Studio' }];
		const fetch = vi.fn(async (input: RequestInfo | URL) => {
			const path = new Request(input).url;
			if (path === 'http://localhost/api/v1/account/workspaces') return Response.json(entries);
			return new Response(null, { status: 403 });
		});
		const event = createMockLoadEvent({
			fetch,
			params: { tenantId },
			parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions: ['assistant.use'] } })
		});
		const result = await load(event as LoadEvent);
		expect(result).toMatchObject({ destinations: entries, assistantAvailable: false });
		expect(fetch.mock.calls.map(([r]) => new Request(r).url).sort()).toEqual([
			'http://localhost/api/v1/account/workspaces',
			'http://localhost/api/v1/t/' + tenantId + '/assistant/status'
		]);
		expect(event.setHeaders).toHaveBeenCalledWith({ 'cache-control': 'private, no-store' });
	});

	// ── Backend unavailable ─────────────────────────────────────────

	it('backend unavailable - throws 503 error', async () => {
		try {
			await load(mockLoadEvent({ backendError: 'backend_unavailable' }));
			expect.fail('Expected error to be thrown');
		} catch (e) {
			expect(isHttpError(e, 503)).toBe(true);
		}
	});

	it('backend unavailable takes precedence over missing user', async () => {
		try {
			await load(mockLoadEvent({ backendError: 'backend_unavailable', hadSession: true }));
			expect.fail('Expected error to be thrown');
		} catch (e) {
			// Should throw 503, not redirect - backend error is checked first
			expect(isHttpError(e, 503)).toBe(true);
			expect(isRedirect(e)).toBe(false);
		}
	});

	// ── Session expired detection ───────────────────────────────────

	it('no user, no prior session - redirects to /login', async () => {
		await expectRedirect(() => load(mockLoadEvent()), 303, '/login');
	});

	it('no user, had session - redirects with session_expired reason', async () => {
		await expectRedirect(
			() => load(mockLoadEvent({ hadSession: true })),
			303,
			'/login?reason=session_expired'
		);
	});
});

it.each([
	['00000000-0000-0000-0000-00000000000c', true, true],
	[null, true, false],
	['00000000-0000-0000-0000-00000000000c', false, false]
] as const)(
	'checks workspace assistant status without a platform grant (%s, available %s)',
	async (membershipId, isAvailable, allowed) => {
		const tenantId = '00000000-0000-0000-0000-00000000000a';
		const fetch = vi.fn(async (input: RequestInfo | URL) => {
			const path = new Request(input).url;
			return Response.json(path.endsWith('/status') ? { isAvailable, membershipId } : []);
		});
		const event = createMockLoadEvent({
			fetch,
			params: { tenantId },
			parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions: [] } })
		});
		expect(await load(event as LoadEvent)).toMatchObject({ assistantAvailable: allowed });
	}
);
