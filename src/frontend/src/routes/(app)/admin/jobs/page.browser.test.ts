import { expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { page, userEvent } from 'vitest/browser';
import { browserClient } from '#lib/api';
import { MOCK_USER } from '../../../../test-utils';
import Page from './+page.svelte';

it('keeps restore retryable and dismisses confirmation on permission loss', async () => {
	const post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('offline'));
	const props = (manage: boolean) =>
		({
			data: {
				jobs: [],
				user: { ...MOCK_USER, permissions: manage ? ['jobs.view', 'jobs.manage'] : ['jobs.view'] }
			}
		}) as never;
	const screen = await render(Page, props(true));
	const trigger = screen.getByRole('button', { name: 'Restore Jobs' });
	await trigger.click();
	const dialog = page.getByRole('dialog');
	expect(post).not.toHaveBeenCalled();
	await dialog.getByRole('button', { name: 'Restore Jobs' }).click();
	await expect.element(dialog).toHaveFocus();
	await userEvent.keyboard('{Escape}');
	await expect.element(trigger).toHaveFocus();
	await trigger.click();
	await screen.rerender(props(false));
	await expect.element(dialog).not.toBeInTheDocument();
	await screen.rerender(props(true));
	await expect.element(trigger).toBeVisible();
	expect(dialog.query()).toBeNull();
	expect(post).toHaveBeenCalledOnce();
});
