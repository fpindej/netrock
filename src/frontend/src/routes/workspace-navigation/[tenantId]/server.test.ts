import { expect, it, vi } from 'vitest';
import { createMockLoadEvent } from '../../../test-utils';
import { GET } from './+server';

const user = '00000000-0000-0000-0000-0000000000a1';
const tenant = '00000000-0000-0000-0000-0000000000b1';
const membership = '00000000-0000-0000-0000-0000000000c1';

const access = {
	tenantId: tenant,
	name: 'Team',
	membershipId: membership,
	canManageMembers: true,
	isOwner: true,
	permissions: ['roles.view']
};

function call(
	fetch: typeof globalThis.fetch,
	{ tenantId = tenant, search = '', headers = {} as Record<string, string> } = {}
) {
	const url = new URL('http://localhost/workspace-navigation/' + tenantId + search);
	return GET(
		createMockLoadEvent({
			url,
			params: { tenantId },
			fetch,
			request: new Request(url, { headers })
		}) as unknown as Parameters<typeof GET>[0]
	);
}

function api(me: Response | (() => Response), authority: () => Response | Promise<Response>) {
	return vi.fn(async (input: RequestInfo | URL) => {
		const path = new URL(new Request(input).url).pathname;
		if (path === '/api/users/me') return typeof me === 'function' ? me() : me.clone();
		if (path === '/api/v1/t/' + tenant + '/authority') return authority();
		return new Response(null, { status: 401 });
	});
}

const signedIn = () => Response.json({ id: user, username: 'a', email: 'a', hasAvatar: false });

it('returns the signed-in account and the access checked now, never cached', async () => {
	const fetch = api(signedIn, () => Response.json({ ...access, extra: 'dropped' }));
	const response = await call(fetch, { headers: { 'sec-fetch-site': 'same-origin' } });
	expect(response.status).toBe(200);
	expect(response.headers.get('cache-control')).toBe('private, no-store');
	expect(await response.json()).toEqual({ userId: user, workspace: access });
});

it.each([
	['a query', { search: '?membershipId=' + membership }],
	['an empty query', { search: '?x' }],
	['a cross-site request', { headers: { 'sec-fetch-site': 'cross-site' } }],
	['a same-site request', { headers: { 'sec-fetch-site': 'same-site' } }]
])('refuses %s before calling the API', async (_, options) => {
	const fetch = vi.fn();
	const response = await call(fetch, options);
	expect(response.status).toBe(400);
	expect(response.headers.get('cache-control')).toBe('private, no-store');
	expect(fetch).not.toHaveBeenCalled();
});

it.each(['..', tenant.toUpperCase(), '00000000-0000-0000-0000-000000000000'])(
	'refuses a malformed workspace %j before calling the API',
	async (tenantId) => {
		const fetch = vi.fn();
		expect((await call(fetch, { tenantId })).status).toBe(404);
		expect(fetch).not.toHaveBeenCalled();
	}
);

it('reports a signed-out caller without reading the workspace', async () => {
	const fetch = api(new Response(null, { status: 401 }), () => Response.json(access));
	expect((await call(fetch)).status).toBe(401);
	expect(fetch.mock.calls.some(([r]) => new Request(r).url.includes('/authority'))).toBe(false);
});

it('reports an unavailable backend as transient', async () => {
	const fetch = api(new Response(null, { status: 503 }), () => Response.json(access));
	expect((await call(fetch)).status).toBe(503);
});

it.each([
	[403, 403],
	[404, 404],
	[500, 502]
])('maps authority %i to %i without a body', async (upstream, expected) => {
	const response = await call(api(signedIn, () => new Response(null, { status: upstream })));
	expect(response.status).toBe(expected);
	expect(await response.text()).toBe('');
});

it('refuses access for another workspace', async () => {
	const fetch = api(signedIn, () =>
		Response.json({ ...access, tenantId: '00000000-0000-0000-0000-0000000000b2' })
	);
	expect((await call(fetch)).status).toBe(502);
});

it('fails closed when the authority read throws', async () => {
	const fetch = api(signedIn, () => Promise.reject(new TypeError('offline')));
	expect((await call(fetch)).status).toBe(502);
});
