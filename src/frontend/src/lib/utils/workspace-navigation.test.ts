/**
 * Tests for the tab-scoped workspace navigation selector. Runs in the node environment with a
 * Map-backed storage and a stubbed fetch.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
	WORKSPACE_SELECTION_KEY,
	checkWorkspaceSelection,
	clearWorkspaceSelection,
	readWorkspaceSelection,
	rememberWorkspaceSelection,
	type SelectionStorage
} from './workspace-navigation';

const user = '00000000-0000-0000-0000-0000000000a1';
const other = '00000000-0000-0000-0000-0000000000a2';
const tenant = '00000000-0000-0000-0000-0000000000b1';
const membership = '00000000-0000-0000-0000-0000000000c1';
const rejoined = '00000000-0000-0000-0000-0000000000c2';

class MemoryStorage implements SelectionStorage {
	readonly items = new Map<string, string>();
	getItem(key: string) {
		return this.items.get(key) ?? null;
	}
	setItem(key: string, value: string) {
		this.items.set(key, value);
	}
	removeItem(key: string) {
		this.items.delete(key);
	}
}

const access = (overrides: Record<string, unknown> = {}) => ({
	tenantId: tenant,
	name: 'Team',
	membershipId: membership,
	canManageMembers: false,
	isOwner: false,
	permissions: ['roles.view'],
	...overrides
});

let storage: MemoryStorage;

beforeEach(() => {
	storage = new MemoryStorage();
	vi.stubGlobal('sessionStorage', storage);
});

afterEach(() => {
	vi.unstubAllGlobals();
});

function remember(userId = user, membershipId = membership) {
	rememberWorkspaceSelection(userId, { tenantId: tenant, membershipId });
}

function respond(body: unknown, status = 200) {
	return vi.fn(async () => (status === 200 ? Response.json(body) : new Response(null, { status })));
}

describe('remembering', () => {
	it('stores only the account, workspace and membership ids', () => {
		rememberWorkspaceSelection(
			user,
			access({ canManageMembers: true, isOwner: true, permissions: ['members.manage'] })
		);
		expect(JSON.parse(storage.getItem(WORKSPACE_SELECTION_KEY) ?? '')).toEqual({
			v: 1,
			userId: user,
			tenantId: tenant,
			membershipId: membership
		});
	});

	it('returns the selector only to the account that saved it and removes it for another', () => {
		remember();
		expect(readWorkspaceSelection(user)).toEqual({
			userId: user,
			tenantId: tenant,
			membershipId: membership
		});
		expect(readWorkspaceSelection(other)).toBeNull();
		expect(storage.items.size).toBe(0);
	});

	it.each([
		'not json',
		JSON.stringify({ v: 1, userId: user, tenantId: tenant }),
		JSON.stringify({ v: 2, userId: user, tenantId: tenant, membershipId: membership }),
		JSON.stringify({ v: 1, userId: user, tenantId: '../x', membershipId: membership }),
		JSON.stringify({
			v: 1,
			userId: user,
			tenantId: tenant,
			membershipId: membership,
			permissions: ['roles.view']
		})
	])('removes an unreadable selector %j', (raw) => {
		storage.setItem(WORKSPACE_SELECTION_KEY, raw);
		expect(readWorkspaceSelection(user)).toBeNull();
		expect(storage.items.size).toBe(0);
	});

	it('refuses ids that are not canonical and removes the older selector', () => {
		remember();
		rememberWorkspaceSelection(user, { tenantId: tenant.toUpperCase(), membershipId: membership });
		expect(storage.items.size).toBe(0);
	});

	it('removes the older selector when storage is full', () => {
		remember();
		vi.spyOn(storage, 'setItem').mockImplementation(() => {
			throw new DOMException('full', 'QuotaExceededError');
		});
		remember(user, rejoined);
		expect(storage.items.size).toBe(0);
	});

	it('clears on sign-out', () => {
		remember();
		clearWorkspaceSelection();
		expect(storage.items.size).toBe(0);
	});

	it('stays silent without storage (SSR) and when storage throws', async () => {
		vi.stubGlobal('sessionStorage', undefined);
		const fetch = vi.fn();
		expect(() => remember()).not.toThrow();
		expect(readWorkspaceSelection(user)).toBeNull();
		expect(() => clearWorkspaceSelection()).not.toThrow();
		expect(await checkWorkspaceSelection(user, { fetch })).toEqual({ status: 'none' });

		const blocked: SelectionStorage = {
			getItem: () => {
				throw new DOMException('blocked', 'SecurityError');
			},
			setItem: () => {
				throw new DOMException('blocked', 'SecurityError');
			},
			removeItem: () => {
				throw new DOMException('blocked', 'SecurityError');
			}
		};
		expect(() => rememberWorkspaceSelection(user, access(), blocked)).not.toThrow();
		expect(await checkWorkspaceSelection(user, { fetch, storage: blocked })).toEqual({
			status: 'none'
		});
		expect(fetch).not.toHaveBeenCalled();
	});
});

describe('checking', () => {
	it('does not call the server when nothing is remembered for this account', async () => {
		const fetch = vi.fn();
		expect(await checkWorkspaceSelection(user, { fetch })).toEqual({ status: 'none' });
		remember(other);
		expect(await checkWorkspaceSelection(user, { fetch })).toEqual({ status: 'none' });
		expect(fetch).not.toHaveBeenCalled();
		expect(storage.items.size).toBe(0);
	});

	it('asks fresh, same-origin, without account or membership ids in the URL', async () => {
		remember();
		const fetch = respond({ userId: user, workspace: access() });
		expect(await checkWorkspaceSelection(user, { fetch })).toEqual({
			status: 'valid',
			workspace: access()
		});
		const [url, init] = fetch.mock.calls[0] as unknown as [string, RequestInit];
		expect(url).toBe('/workspace-navigation/' + tenant);
		expect(url).not.toContain(user);
		expect(url).not.toContain(membership);
		expect(init).toMatchObject({
			method: 'GET',
			cache: 'no-store',
			credentials: 'same-origin',
			redirect: 'error'
		});
		expect(storage.items.size).toBe(1);
	});

	it.each([
		['another account', { userId: other, workspace: access() }],
		['a rejoined membership', { userId: user, workspace: access({ membershipId: rejoined }) }],
		[
			'another workspace',
			{ userId: user, workspace: access({ tenantId: '00000000-0000-0000-0000-0000000000b2' }) }
		]
	])('clears and shows nothing for %s', async (_, body) => {
		remember();
		expect(await checkWorkspaceSelection(user, { fetch: respond(body) })).toEqual({
			status: 'cleared'
		});
		expect(storage.items.size).toBe(0);
	});

	it.each([400, 401, 403, 404])('clears after %i', async (status) => {
		remember();
		expect(await checkWorkspaceSelection(user, { fetch: respond(null, status) })).toEqual({
			status: 'cleared'
		});
		expect(storage.items.size).toBe(0);
	});

	it.each([429, 500, 502, 503])('keeps the selector but shows nothing after %i', async (status) => {
		remember();
		expect(await checkWorkspaceSelection(user, { fetch: respond(null, status) })).toEqual({
			status: 'unavailable'
		});
		expect(storage.items.size).toBe(1);
	});

	it.each([
		['a network error', vi.fn(async () => Promise.reject(new TypeError('offline')))],
		['a malformed body', vi.fn(async () => new Response('<html>', { status: 200 }))],
		['a missing name', respond({ userId: user, workspace: access({ name: ' ' }) })],
		['unexpected grant data', respond({ userId: user, workspace: access({ roles: [] }) })],
		['unexpected top-level data', respond({ userId: user, workspace: access(), email: 'x' })]
	])('fails closed on %s', async (_, fetch) => {
		remember();
		expect(await checkWorkspaceSelection(user, { fetch })).toEqual({ status: 'unavailable' });
		expect(storage.items.size).toBe(1);
	});

	it('returns a copy, so later changes to the response cannot change the result', async () => {
		remember();
		const body = { userId: user, workspace: access() };
		const fetch = vi.fn(async () => Response.json(body));
		const result = await checkWorkspaceSelection(user, { fetch });
		expect(result.status === 'valid' && result.workspace.permissions).toEqual(['roles.view']);
	});

	it('does nothing once aborted, before or during the request', async () => {
		remember();
		const before = new AbortController();
		before.abort();
		const unused = vi.fn();
		expect(await checkWorkspaceSelection(user, { fetch: unused, signal: before.signal })).toEqual({
			status: 'aborted'
		});
		expect(unused).not.toHaveBeenCalled();

		const during = new AbortController();
		const fetch = vi.fn(async (_: RequestInfo | URL, init?: RequestInit) => {
			during.abort();
			init?.signal?.throwIfAborted();
			return new Response(null, { status: 404 });
		});
		expect(await checkWorkspaceSelection(user, { fetch, signal: during.signal })).toEqual({
			status: 'aborted'
		});

		const late = new AbortController();
		const resolved = vi.fn(async () => {
			late.abort();
			return new Response(null, { status: 404 });
		});
		expect(await checkWorkspaceSelection(user, { fetch: resolved, signal: late.signal })).toEqual({
			status: 'aborted'
		});
		expect(storage.items.size).toBe(1);
	});

	it('keeps a newer selection written while the check was in flight', async () => {
		remember();
		const fetch = vi.fn(async () => {
			remember(user, rejoined);
			return new Response(null, { status: 404 });
		});
		expect(await checkWorkspaceSelection(user, { fetch })).toEqual({ status: 'cleared' });
		expect(readWorkspaceSelection(user)?.membershipId).toBe(rejoined);
	});
});
