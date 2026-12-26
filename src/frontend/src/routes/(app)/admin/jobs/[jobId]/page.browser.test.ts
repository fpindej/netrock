import { expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { page, userEvent } from 'vitest/browser';
import { browserClient } from '#lib/api';
import { MOCK_USER } from '../../../../../test-utils';
import Page from './+page.svelte';
import '../../../../../styles/index.css';

it('keeps failure details keyboard accessible to viewers and drops stale management dialogs', async () => {
	await page.viewport(320, 640);
	const props = (id: string, manage: boolean) =>
		({
			data: {
				user: { ...MOCK_USER, permissions: manage ? ['jobs.view', 'jobs.manage'] : ['jobs.view'] },
				job: {
					id,
					cron: '0 * * * *',
					isPaused: false,
					lastRunOutcome: 'Retrying',
					executionHistory: [
						{
							jobId: 'execution',
							status: 'Failed',
							startedAt: '2026-03-15T12:00:00Z',
							error: 'Synthetic timeout'
						}
					]
				}
			}
		}) as never;
	const post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('unexpected trigger'));
	const screen = await render(Page, props('cleanup', false));
	const trigger = screen.getByRole('button', { name: 'Trigger Now' });
	expect(trigger.query()).toBeNull();
	const view = screen.getByRole('button', { name: /View error from/ });
	expect(view.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
	(view.element() as HTMLElement).focus();
	await userEvent.keyboard('{Enter}');
	const dialog = page.getByRole('dialog');
	await expect.element(dialog.getByText('Synthetic timeout')).toBeVisible();
	await userEvent.keyboard('{Escape}');
	await expect.element(view).toHaveFocus();
	await screen.rerender(props('cleanup', true));
	await trigger.click();
	await expect.element(dialog).toBeVisible();
	await screen.rerender(props('another-job', true));
	await expect.element(dialog).not.toBeInTheDocument();
	expect(post).not.toHaveBeenCalled();
});
