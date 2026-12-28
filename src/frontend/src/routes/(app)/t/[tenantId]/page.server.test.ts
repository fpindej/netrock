import { expect, it, vi } from 'vitest';
import { createMockLoadEvent } from '../../../../test-utils';
import { actions, load } from './+page.server';

const a = '00000000-0000-0000-0000-00000000000a';
const b = '00000000-0000-0000-0000-00000000000b';
const member = '00000000-0000-0000-0000-00000000000c';

function event(tenantId: string, fetch: typeof globalThis.fetch, edit?: URLSearchParams) {
	return createMockLoadEvent({
		url: new URL('http://localhost/t/' + tenantId),
		params: { tenantId },
		fetch,
		request: new Request('http://localhost/t/' + tenantId, edit && { method: 'POST', body: edit })
	}) as unknown as Parameters<typeof actions.default>[0] & Parameters<typeof load>[0];
}

function form(workspace = a, name = '  Příprava  ') {
	return new URLSearchParams({ workspace, membership: member, name });
}

it('keeps simultaneous tabs with identical labels bound to the URL', async () => {
	const fetch = vi.fn(async (input: RequestInfo | URL) => {
		const path = new URL(new Request(input).url).pathname;
		if (path.endsWith('/roles'))
			return Response.json({
				membershipId: member,
				revision: 'r1',
				roles: [],
				canManage: true,
				grantablePermissions: ['roles.view']
			});
		const tenantId = path.split('/')[4];
		return Response.json({
			tenantId,
			membershipId: member,
			name: 'Team',
			canManageMembers: tenantId === a,
			isOwner: tenantId === a,
			permissions: []
		});
	});
	const [first, second] = await Promise.all([load(event(a, fetch)), load(event(b, fetch))]);
	expect(first).toMatchObject({
		workspace: { tenantId: a, canManageMembers: true, isOwner: true }
	});
	expect(second).toMatchObject({
		workspace: { tenantId: b, canManageMembers: false, isOwner: false },
		roles: null
	});
	expect(
		fetch.mock.calls.map(([r]) => new Request(r).url).filter((path) => path.endsWith('/roles'))
	).toEqual(['http://localhost/api/v1/t/' + a + '/roles']);
});

it.each(['..', 'a/b', a.toUpperCase(), a + '\n', a.replace('a', '0')])(
	'rejects a malformed route %j before calling the API',
	async (id) => {
		const fetch = vi.fn();
		await expect(load(event(id, fetch))).rejects.toMatchObject({ status: 404 });
		expect(fetch).not.toHaveBeenCalled();
	}
);

it('refuses a response for another workspace and never follows a fallback destination', async () => {
	const fetch = vi.fn(async () => Response.json({ tenantId: b, membershipId: member }));
	await expect(load(event(a, fetch))).rejects.toMatchObject({ status: 502 });
	expect(fetch).toHaveBeenCalledTimes(1);
});

it('sends only the trimmed name and membership precondition to the rendered address', async () => {
	const fetch = vi.fn(async (input: RequestInfo | URL) => {
		expect(input).toBeInstanceOf(Request);
		return new Response(null, { status: 204 });
	});
	await expect(actions.default(event(a, fetch, form()))).rejects.toMatchObject({
		status: 303,
		location: '/t/' + a
	});
	const request = new Request(fetch.mock.calls[0]![0]);
	expect(request.method).toBe('PUT');
	expect(request.url).toBe('http://localhost/api/v1/t/' + a + '/name');
	expect(await request.json()).toEqual({ expectedMembershipId: member, name: 'Příprava' });
});

it('rejects retargeted forms, duplicate inputs, and invalid names before any write', async () => {
	const fetch = vi.fn();
	const conflict = form();
	conflict.append('tenantId', b);
	const duplicate = form();
	duplicate.append('membership', member);
	for (const fields of [
		form(b),
		conflict,
		duplicate,
		form(a, '  '),
		form(a, 'two\nlines'),
		form(a, 'x'.repeat(129))
	]) {
		expect(await actions.default(event(a, fetch, fields))).toMatchObject({ status: 400 });
	}
	expect(fetch).not.toHaveBeenCalled();
});

it.each([401, 403, 404])('preserves authority denial status %i', async (status) => {
	const fetch = vi.fn(async () => Response.json({}, { status }));
	await expect(load(event(a, fetch))).rejects.toMatchObject({ status });
});
it.each([400, 401, 403, 404, 409, 502])(
	'does not replay a rejected or uncertain save (%i)',
	async (status) => {
		const fetch = vi.fn(async () => {
			if (status === 502) throw new Error('lost acknowledgment');
			return Response.json({}, { status });
		});
		const result = actions.default(event(a, fetch, form()));
		if (status === 403) expect(await result).toMatchObject({ status, data: { recheck: true } });
		else if (status === 401 || status === 404)
			await expect(result).rejects.toMatchObject({ status });
		else expect(await result).toMatchObject({ status });
		expect(fetch).toHaveBeenCalledTimes(1);
	}
);

it('refuses competing query and header selectors without forwarding the request', async () => {
	const fetch = vi.fn();
	for (const selector of ['query', 'header']) {
		const input = event(a, fetch, form());
		if (selector === 'query') input.url.searchParams.set('WorkspaceId', b);
		else input.request.headers.set('X-Tenant-Id', b);
		await expect(load(input)).rejects.toMatchObject({ status: 400 });
		expect(await actions.default(input)).toMatchObject({ status: 400 });
	}
	expect(fetch).not.toHaveBeenCalled();
});

it('does not render a malformed authority as an owner', async () => {
	const fetch = vi.fn(async () =>
		Response.json({
			tenantId: a,
			membershipId: member,
			name: 'Team',
			isOwner: 'false',
			permissions: []
		})
	);
	await expect(load(event(a, fetch))).rejects.toMatchObject({ status: 502 });
});

it.each([200, 404, 503])(
	'refuses stale owner data or isolates a role service failure (%i)',
	async (status) => {
		const fetch = vi
			.fn()
			.mockResolvedValueOnce(
				Response.json({
					tenantId: a,
					membershipId: member,
					name: 'Team',
					canManageMembers: true,
					isOwner: true,
					permissions: []
				})
			)
			.mockResolvedValueOnce(
				Response.json(
					{
						membershipId: b,
						revision: 'r1',
						roles: [],
						canManage: false,
						grantablePermissions: []
					},
					{ status }
				)
			);
		const result = load(event(a, fetch));
		if (status === 503)
			expect(await result).toMatchObject({ workspace: { tenantId: a }, roles: null });
		else await expect(result).rejects.toMatchObject({ status: status === 200 ? 502 : status });
	}
);

it('loads the inventory when a workspace reader has an explicit local grant', async () => {
	const fetch = vi
		.fn()
		.mockResolvedValueOnce(
			Response.json({
				tenantId: a,
				membershipId: member,
				name: 'Team',
				canManageMembers: false,
				isOwner: false,
				permissions: ['roles.view']
			})
		)
		.mockResolvedValueOnce(
			Response.json({
				membershipId: member,
				revision: 'r1',
				roles: [],
				canManage: false,
				grantablePermissions: []
			})
		);
	expect(await load(event(a, fetch))).toMatchObject({
		roles: { membershipId: member, grantablePermissions: [] }
	});
});

it.each([403, 200])('rechecks lost ownership and clears the inventory after %i', async (status) => {
	const access = {
		tenantId: a,
		membershipId: member,
		name: 'Team',
		canManageMembers: true,
		isOwner: true,
		permissions: []
	};
	const fetch = vi
		.fn()
		.mockResolvedValueOnce(Response.json(access))
		.mockResolvedValueOnce(
			Response.json(
				{
					membershipId: member,
					revision: 'r1',
					roles: [],
					canManage: false,
					grantablePermissions: []
				},
				{ status }
			)
		)
		.mockResolvedValueOnce(Response.json({ ...access, canManageMembers: false, isOwner: false }));
	expect(await load(event(a, fetch))).toMatchObject({
		workspace: { canManageMembers: false, isOwner: false },
		roles: null
	});
	expect(fetch).toHaveBeenCalledTimes(3);
});

function memberPage(
	overrides = {},
	status = 200,
	owner = true,
	transfer = Response.json({ tenantId: a, membershipId: member, transfer: null }),
	pending = Response.json({ tenantId: a, membershipId: member, items: [] })
) {
	const access = {
		tenantId: a,
		membershipId: member,
		name: 'Team',
		canManageMembers: owner,
		isOwner: owner,
		permissions: ['roles.view']
	};
	const members = {
		tenantId: a,
		membershipId: member,
		totalCount: 11,
		pageNumber: 2,
		pageSize: 10,
		items: [
			{
				membershipId: b,
				email: 'member@example.com',
				isSuspended: false,
				isOwner: false,
				roleIds: [],
				canGrantRoles: true,
				canManage: true
			}
		],
		...overrides
	};
	const fetch = vi
		.fn()
		.mockResolvedValueOnce(Response.json(access))
		.mockResolvedValueOnce(
			Response.json({
				membershipId: member,
				revision: 'r1',
				roles: [],
				canManage: owner,
				grantablePermissions: []
			})
		)
		.mockResolvedValueOnce(Response.json(members, { status }))
		.mockResolvedValueOnce(transfer)
		.mockResolvedValueOnce(pending)
		.mockResolvedValueOnce(Response.json({ ...access, canManageMembers: false, isOwner: false }));
	const input = event(a, fetch);
	input.url.search = '?view=members&page=2';
	return { input, fetch, members };
}

it('loads members and roles without fetching owner resources for a delegate', async () => {
	const fetch = vi
		.fn()
		.mockResolvedValueOnce(
			Response.json({
				tenantId: a,
				membershipId: member,
				name: 'Team',
				isOwner: false,
				canManageMembers: true,
				permissions: ['workspace.members.manage']
			})
		)
		.mockResolvedValueOnce(
			Response.json({
				membershipId: member,
				revision: 'r1',
				roles: [],
				canManage: false,
				grantablePermissions: []
			})
		)
		.mockResolvedValueOnce(
			Response.json({
				tenantId: a,
				membershipId: member,
				totalCount: 0,
				pageNumber: 1,
				pageSize: 10,
				items: []
			})
		);
	const input = event(a, fetch);
	input.url.search = '?view=members';
	expect(await load(input)).toMatchObject({
		view: 'members',
		members: { items: [] },
		roles: { canManage: false },
		transferReview: null,
		pendingInvitations: null
	});
	expect(
		fetch.mock.calls.map(([r]) => new URL(new Request(r).url).pathname.split('/').at(-1))
	).toEqual(['authority', 'roles', 'members']);
});

it('loads the requested member page for the current owner', async () => {
	const { input, fetch, members } = memberPage();
	expect(await load(input)).toMatchObject({
		members,
		view: 'members',
		transferReview: { transfer: null },
		pendingInvitations: []
	});
	expect(new Request(fetch.mock.calls[2]![0]).url).toBe(
		'http://localhost/api/v1/t/' + a + '/members?pageNumber=2&pageSize=10'
	);
	const reader = memberPage({}, 200, false);
	expect(await load(reader.input)).toMatchObject({ members: null, view: 'overview' });
	expect(reader.fetch).toHaveBeenCalledTimes(2);
});
it.each([
	{ tenantId: b },
	{ membershipId: b },
	{ pageNumber: 3 },
	{ pageSize: 50 },
	{ items: [{}] }
])('rejects a mismatched member response %o', async (bad) => {
	await expect(load(memberPage(bad).input)).rejects.toMatchObject({ status: 502 });
});
it('discards local roles and members if ownership changed between reads', async () => {
	const { input, fetch } = memberPage({}, 403);
	expect(await load(input)).toMatchObject({
		workspace: { canManageMembers: false, isOwner: false },
		roles: null,
		members: null,
		view: 'overview'
	});
	expect(fetch).toHaveBeenCalledTimes(6);
});
it('returns to the first page after the last member on a later page leaves', async () => {
	await expect(load(memberPage({ items: [], totalCount: 10 }).input)).rejects.toMatchObject({
		status: 303,
		location: '/t/' + a + '?view=members'
	});
});

it('withholds owner actions if the review endpoints fail', async () => {
	const { input } = memberPage(
		{},
		200,
		true,
		new Response(null, { status: 503 }),
		new Response(null, { status: 429 })
	);
	expect(await load(input)).toMatchObject({
		view: 'members',
		transferReview: null,
		pendingInvitations: null
	});
});
it('prioritizes lost membership over a failed member request', async () => {
	const { input } = memberPage({}, 503, true, undefined, new Response(null, { status: 404 }));
	await expect(load(input)).rejects.toMatchObject({ status: 404 });
});
it('drops all lists on loss of invitation authority', async () => {
	const { input } = memberPage({}, 200, true, undefined, new Response(null, { status: 403 }));
	expect(await load(input)).toMatchObject({
		workspace: { canManageMembers: false, isOwner: false },
		members: null,
		roles: null,
		view: 'overview',
		transferReview: null,
		pendingInvitations: null
	});
});
it.each([
	{ tenantId: b, membershipId: member, transfer: null },
	{ tenantId: a, membershipId: b, transfer: null },
	{ tenantId: a, membershipId: member, transfer: {} },
	{ tenantId: a, membershipId: member }
])('rejects mismatched or incomplete ownership review %o', async (row) => {
	await expect(load(memberPage({}, 200, true, Response.json(row)).input)).rejects.toMatchObject({
		status: 502
	});
});
it('rejects an invitation list from a previous membership', async () => {
	const pending = Response.json({ tenantId: a, membershipId: b, items: [] });
	await expect(load(memberPage({}, 200, true, undefined, pending).input)).rejects.toMatchObject({
		status: 502
	});
});

const policy = {
	membershipId: member,
	revision: '00000000-0000-0000-0000-000000000000',
	isEnabled: true,
	personalKeysEnabled: false,
	historyEnabled: true,
	deploymentHistoryEnabled: false,
	workspaceCeiling: 250,
	memberCeiling: 20,
	workspaceLimit: null,
	memberLimit: 0
};
function policyPage(response: Response, isOwner = true) {
	const access = {
		tenantId: a,
		membershipId: member,
		name: 'Team',
		isOwner,
		canManageMembers: isOwner,
		permissions: []
	};
	const fetch = vi
		.fn()
		.mockResolvedValueOnce(Response.json(access))
		.mockResolvedValueOnce(response)
		.mockResolvedValueOnce(Response.json({ ...access, canManageMembers: false, isOwner: false }));
	const input = event(a, fetch);
	input.url.searchParams.set('view', 'assistant');
	return { input, fetch };
}
it('loads only the owner policy and retains the distinction between zero and inherited limits', async () => {
	const { input, fetch } = policyPage(Response.json(policy));
	expect(await load(input)).toMatchObject({
		view: 'assistant',
		assistantPolicy: policy,
		roles: null
	});
	expect(fetch).toHaveBeenCalledTimes(2);
	expect(new Request(fetch.mock.calls[1]![0]).url).toBe(
		'http://localhost/api/v1/t/' + a + '/assistant/policy'
	);
	const reader = policyPage(Response.json(policy), false);
	expect(await load(reader.input)).toMatchObject({ view: 'overview', assistantPolicy: null });
	expect(reader.fetch).toHaveBeenCalledOnce();
});
it.each([
	{ membershipId: b },
	{ revision: 'bad' },
	{ memberLimit: -1 },
	{ workspaceLimit: undefined },
	{ workspaceCeiling: null },
	{ memberCeiling: -1 },
	{ isEnabled: null },
	{ deploymentHistoryEnabled: undefined }
])('rejects a stale or malformed workspace policy %o', async (bad) => {
	await expect(load(policyPage(Response.json({ ...policy, ...bad })).input)).rejects.toMatchObject({
		status: 502
	});
});
it('never invents defaults when the assistant policy is unavailable or ownership has changed', async () => {
	expect(await load(policyPage(new Response(null, { status: 503 })).input)).toMatchObject({
		view: 'assistant',
		assistantPolicy: null
	});
	expect(await load(policyPage(new Response(null, { status: 403 })).input)).toMatchObject({
		view: 'overview',
		assistantPolicy: null,
		workspace: { canManageMembers: false, isOwner: false }
	});
});

const logEntry = {
	action: 'workspace_member.suspended',
	actorMembershipId: member,
	occurredAt: '2026-10-11T12:15:00Z',
	targetType: 'Membership',
	targetId: b
};
const logPage = {
	tenantId: a,
	membershipId: member,
	pageSize: 10,
	pageNumber: 1,
	totalCount: 1,
	items: [logEntry]
};
function activityPage(response: Response, owner = true) {
	const request = policyPage(response, owner);
	request.input.url.searchParams.set('view', 'audit');
	request.input.url.searchParams.set('member', b);
	return request;
}
it('pins the viewing owner separately from the membership filter', async () => {
	const { input, fetch } = activityPage(Response.json(logPage));
	expect(await load(input)).toMatchObject({ view: 'audit', filterMember: b, audit: logPage });
	expect(fetch).toHaveBeenCalledTimes(2);
	const url = new URL(new Request(fetch.mock.calls[1]![0]).url);
	expect(url.pathname).toBe('/api/v1/t/' + a + '/audit');
	expect(Object.fromEntries(url.searchParams)).toEqual({
		expectedMembershipId: member,
		membershipId: b,
		pageNumber: '1',
		pageSize: '10'
	});
	const reader = activityPage(Response.json(logPage), false);
	expect(await load(reader.input)).toMatchObject({ view: 'overview', audit: null });
	expect(reader.fetch).toHaveBeenCalledOnce();
});
it.each([
	{ tenantId: b },
	{ membershipId: b },
	{ pageNumber: 2 },
	{ items: [{ ...logEntry, targetType: 'Role' }] },
	{ items: [{ ...logEntry, occurredAt: 'yesterday' }] }
])('rejects mismatched workspace activity %o', async (bad) => {
	const { input } = activityPage(Response.json({ ...logPage, ...bad }));
	await expect(load(input)).rejects.toMatchObject({ status: 502 });
});
it('rechecks authority when the workspace owner loses access during an audit request', async () => {
	const { input } = activityPage(new Response(null, { status: 403 }));
	expect(await load(input)).toMatchObject({
		view: 'overview',
		workspace: { canManageMembers: false, isOwner: false },
		audit: null
	});
});
