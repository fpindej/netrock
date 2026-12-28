import { expect, it, vi } from 'vitest';
import { createMockLoadEvent } from '../../../../../test-utils';
import { load } from './+page.server';

const tenantId = '00000000-0000-0000-0000-00000000000a';
const membershipId = '00000000-0000-0000-0000-00000000000b';
const workspace = {
	tenantId,
	membershipId,
	name: 'North',
	canManageMembers: false,
	isOwner: false,
	permissions: ['assistant.use']
};

function event(response: Response) {
	return createMockLoadEvent({
		url: new URL('http://localhost/t/' + tenantId + '/assistant'),
		params: { tenantId },
		fetch: vi.fn().mockResolvedValue(response),
		parent: vi.fn().mockResolvedValue({ assistantStatus: { isAvailable: true, membershipId } })
	}) as unknown as Parameters<typeof load>[0];
}

it('returns current authority for a direct expanded chat URL', async () => {
	expect(await load(event(Response.json(workspace)))).toEqual({ workspace });
});

it.each([{ membershipId: tenantId }, { permissions: [], canManageMembers: true, isOwner: true }])(
	'rejects stale chat admission after a membership change %o',
	async (change) => {
		await expect(load(event(Response.json({ ...workspace, ...change })))).rejects.toMatchObject({
			status: 303,
			location: '/t/' + tenantId
		});
	}
);

it('refuses a revoked workspace even when the parent had chat status', async () => {
	await expect(load(event(new Response(null, { status: 404 })))).rejects.toMatchObject({
		status: 404
	});
});
