import { expect, it, vi } from 'vitest';
import { userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { workspace } from './test-fixtures/workspace';
import AssistantConversations from './AssistantConversations.svelte';

const row = {
	id: '00000000-0000-0000-0000-000000000003',
	title: 'Recent sign-ins',
	updatedAt: '2026-04-14T08:30:00Z'
};
function history(conversations = [row]) {
	return {
		response: new Response(),
		data: { retentionDays: 30, conversations }
	} as unknown as Awaited<ReturnType<typeof browserClient.GET>>;
}

it('keeps focus on the active row when renaming, cancelling or confirming a deletion', async () => {
	const get = vi.spyOn(browserClient, 'GET').mockResolvedValue(history());
	const remove = vi
		.spyOn(browserClient, 'DELETE')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.DELETE>
		>);
	const screen = await render(AssistantConversations, { workspace, select: vi.fn() });
	const button = (name: string) => screen.getByRole('button', { name, exact: true });
	const rename = button('Rename Recent sign-ins');
	const cancel = button('Cancel');
	await rename.click();
	expect(get).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/assistant/history/{expectedMembershipId}',
		expect.objectContaining({ params: { path: workspace }, cache: 'no-store' })
	);
	await expect.element(screen.getByRole('textbox')).toHaveFocus();
	await userEvent.keyboard('{Escape}');
	await expect.element(rename).toHaveFocus();
	const del = button('Delete Recent sign-ins');
	await del.click();
	await expect.element(cancel).toHaveFocus();
	await userEvent.keyboard('{Enter}');
	expect(remove).not.toHaveBeenCalled();
	await expect.element(del).toHaveFocus();
	await del.click();
	get.mockResolvedValue(history([]));
	await button('Delete chat').click();
	await expect.element(button('New saved chat')).toHaveFocus();
	expect(remove).toHaveBeenCalledOnce();
	expect(remove).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/assistant/history/{expectedMembershipId}/{id}',
		expect.objectContaining({ params: { path: { ...workspace, id: row.id } } })
	);
});

it('ignores a late conversation that finishes after leaving history', async () => {
	const request = Promise.withResolvers<Awaited<ReturnType<typeof browserClient.GET>>>();
	const get = vi
		.spyOn(browserClient, 'GET')
		.mockResolvedValueOnce(history())
		.mockReturnValueOnce(request.promise);
	const select = vi.fn();
	const screen = await render(AssistantConversations, {
		workspace,
		select,
		verify: async () => true
	});
	await screen.getByText(row.title, { exact: true }).click();
	await vi.waitFor(() => expect(get).toHaveBeenCalledTimes(2));
	screen.unmount();
	request.resolve({ response: new Response(), data: row } as unknown as Awaited<
		ReturnType<typeof browserClient.GET>
	>);
	await request.promise;
	expect(select).not.toHaveBeenCalled();
});

it('filters a long history locally and clears the search on Escape', async () => {
	const rows = Array.from({ length: 10 }, (_, i) => ({
		...row,
		id: row.id.slice(0, -1) + i,
		title: 'Sample chat ' + i
	}));
	const get = vi.spyOn(browserClient, 'GET').mockResolvedValue(history(rows));
	const screen = await render(AssistantConversations, { workspace, select: vi.fn() });
	const input = screen.getByRole('searchbox', { name: 'Search chat titles' });
	await input.fill('CHAT 4');
	await expect.element(screen.getByText('Sample chat 4', { exact: true })).toBeVisible();
	await expect.element(screen.getByText('Sample chat 3', { exact: true })).not.toBeInTheDocument();
	await input.fill('nothing');
	await expect.element(screen.getByText('No matching chats.')).toBeVisible();
	await userEvent.keyboard('{Escape}');
	await expect.element(screen.getByText('Sample chat 3', { exact: true })).toBeVisible();
	expect(get).toHaveBeenCalledOnce();
});
