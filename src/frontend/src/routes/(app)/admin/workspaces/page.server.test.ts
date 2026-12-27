import { expect, it, vi } from 'vitest';
import { MOCK_USER, createMockLoadEvent } from '../../../../test-utils';
import { load } from './+page.server';

const entry = {
	id: '00000000-0000-0000-0000-000000000022',
	name: 'North',
	status: 'Active',
	offerId: null,
	offerExpiresAt: null
};
function setup(item: object = entry, permissions = ['workspaces.manage']) {
	const catalog = { multiple: true, totalCount: 11, items: [item] };
	const fetch = vi.fn<typeof globalThis.fetch>(async () => Response.json(catalog));
	const event = createMockLoadEvent({
		url: new URL('http://localhost/admin/workspaces?page=2'),
		fetch,
		parent: vi.fn().mockResolvedValue({ user: { ...MOCK_USER, permissions } })
	}) as unknown as Parameters<typeof load>[0];
	return { event, fetch, catalog };
}

it('does not request the directory for a user administrator', async () => {
	const { event, fetch } = setup(entry, ['platform.users.view', 'platform.users.manage']);
	await expect(load(event)).rejects.toMatchObject({ status: 303, location: '/dashboard' });
	expect(fetch).not.toHaveBeenCalled();
});
it('loads only the requested page of operational metadata', async () => {
	const { event, fetch, catalog } = setup();
	expect(await load(event)).toEqual({ catalog, pageSize: 10, pageNumber: 2 });
	expect(fetch).toHaveBeenCalledOnce();
	expect(new Request(fetch.mock.calls[0]![0]).url).toBe(
		'http://localhost/api/v1/admin/workspaces?pageNumber=2&pageSize=10'
	);
});
it.each([{ id: '../..' }, { status: 'Unknown' }, { offerId: entry.id }, { offerExpiresAt: 'bad' }])(
	'rejects unsafe directory entries %o',
	async (bad) => {
		await expect(load(setup({ ...entry, ...bad }).event)).rejects.toMatchObject({ status: 502 });
	}
);
