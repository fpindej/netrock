import { expect, it, vi } from 'vitest';
import { createMockLoadEvent } from '../../../test-utils';
import { load } from './+page.server';

const offer = {
	id: '00000000-0000-0000-0000-000000000001',
	tenantId: '00000000-0000-0000-0000-000000000002',
	name: 'North',
	isRecovery: false,
	isTransfer: false,
	expiresAt: '2030-01-01T12:00:00Z'
};

function inbox(fetch: typeof globalThis.fetch, emailConfirmed = true) {
	return load(
		createMockLoadEvent({
			fetch,
			parent: async () => ({ user: { emailConfirmed } })
		}) as unknown as Parameters<typeof load>[0]
	);
}
it('loads the signed-in inbox without taking a workspace selector', async () => {
	const fetch = vi
		.fn<typeof globalThis.fetch>()
		.mockResolvedValueOnce(Response.json([offer]))
		.mockResolvedValueOnce(Response.json([]));
	expect(await inbox(fetch, false)).toEqual({ ownerOffers: [], invitations: [] });
	expect(fetch).not.toHaveBeenCalled();
	expect(await inbox(fetch)).toEqual({ ownerOffers: [offer], invitations: [] });
	expect(new Request(fetch.mock.calls[0]![0]).url).toBe(
		'http://localhost/api/v1/account/workspaces/owner-offers'
	);
});
it('keeps Home available on an outage or ambiguous offer', async () => {
	for (const data of [
		[offer, offer],
		[{ ...offer, isRecovery: true, isTransfer: true }],
		[null],
		[{ ...offer, id: '../wrong' }],
		[{ ...offer, expiresAt: 'unknown' }],
		null
	]) {
		expect(await inbox(async () => Response.json(data))).toEqual({
			ownerOffers: null,
			invitations: null
		});
	}
	expect(await inbox(vi.fn().mockRejectedValue(new Error('offline')))).toEqual({
		ownerOffers: null,
		invitations: null
	});
});

it('keeps verified invitations available when ownership offers fail', async () => {
	const invitation = {
		id: offer.id,
		tenantId: offer.tenantId,
		workspaceName: offer.name,
		roleId: null,
		roleName: null,
		expiresAt: offer.expiresAt
	};
	const fetch = vi
		.fn<typeof globalThis.fetch>()
		.mockRejectedValueOnce(new Error('offline'))
		.mockResolvedValueOnce(Response.json([invitation]));
	expect(await inbox(fetch)).toEqual({ ownerOffers: null, invitations: [invitation] });
	expect(new Request(fetch.mock.calls[1]![0]).url).toBe(
		'http://localhost/api/v1/account/workspaces/invitations'
	);
	for (const bad of [
		{ roleName: 'Missing ID' },
		{ roleId: offer.id },
		{ tenantId: '../wrong' },
		{ expiresAt: null }
	]) {
		const response = vi
			.fn<typeof globalThis.fetch>()
			.mockResolvedValueOnce(Response.json([offer]))
			.mockResolvedValueOnce(Response.json([{ ...invitation, ...bad }]));
		expect(await inbox(response)).toEqual({ ownerOffers: [offer], invitations: null });
	}
});

it('opens a verified single workspace directly and preserves the explicit account overview', async () => {
	const home = (query: string) =>
		load(
			createMockLoadEvent({
				url: new URL('http://localhost/dashboard' + query),
				parent: async () => ({
					user: { emailConfirmed: false },
					singleWorkspace: { tenantId: offer.tenantId, permissions: [] }
				})
			}) as unknown as Parameters<typeof load>[0]
		);
	await expect(home('')).rejects.toMatchObject({ status: 303, location: '/t/' + offer.tenantId });
	await expect(home('?account')).resolves.toEqual({ ownerOffers: [], invitations: [] });
});
