import { page as appPage } from '$app/state';
import { goto } from '$app/navigation';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { beforeEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { MOCK_USER } from '../../../test-utils';
import MobileShell from '../layout/test-fixtures/MobileShell.svelte';
import '../../../styles/index.css';

const user = {
	...MOCK_USER,
	roles: ['User'],
	permissions: ['assistant.use'],
	hasAvatar: false,
	hasPassword: true,
	twoFactorEnabled: false,
	linkedProviders: []
};
type GetResult = Awaited<ReturnType<typeof browserClient.GET>>;
function status(isAvailable: boolean, id: string = user.id) {
	return vi.spyOn(browserClient, 'GET').mockImplementation(
		async (path) =>
			({
				response: new Response(),
				data: path === '/api/users/me' ? { ...user, id } : { isAvailable }
			}) as unknown as GetResult
	);
}

beforeEach(async () => {
	await page.viewport(1440, 900);
});

it('opens one desktop panel from either trigger, restores focus and keeps the draft', async () => {
	status(true);
	const screen = await render(MobileShell, { user, available: true });
	const trigger = screen.getByRole('button', { name: 'Ask a question' });
	await trigger.click();
	const panel = screen.getByRole('dialog', { name: 'Assistant' });
	await expect.element(panel).toBeVisible();
	const bounds = panel.element().getBoundingClientRect();
	expect(bounds.width).toBe(400);
	expect(bounds.right).toBe(1416);
	expect(bounds.bottom).toBe(876);
	const input = screen.getByLabelText('Your question');
	await expect.element(input).toHaveFocus();
	await input.fill('My draft');
	await userEvent.keyboard('{Escape}');
	await expect.element(trigger).toHaveFocus();
	await screen.getByRole('button', { name: 'Assistant', exact: true }).click();
	await expect.element(input).toHaveValue('My draft');
	expect(document.querySelectorAll('textarea')).toHaveLength(1);
});

it('uses a modal on phones and returns focus to the drawer toggle', async () => {
	await page.viewport(320, 568);
	status(true);
	const screen = await render(MobileShell, { user, available: true });
	const toggle = screen.getByRole('button', { name: 'Toggle sidebar' }).first();
	await toggle.click();
	await screen.getByRole('button', { name: 'Assistant', exact: true }).click();
	const panel = screen.getByRole('dialog', { name: 'Assistant' });
	await expect.element(panel).toBeVisible();
	expect(panel.element().matches(':modal')).toBe(true);
	expect(panel.element().getBoundingClientRect()).toMatchObject({ width: 320, height: 568 });
	await screen.getByRole('button', { name: 'Close assistant' }).click();
	await expect.element(toggle).toHaveFocus();
});

it('clears private data offline and restores only a verified empty panel on reconnect', async () => {
	status(true);
	const screen = await render(MobileShell, { user, available: true });
	const trigger = screen.getByRole('button', { name: 'Ask a question' });
	await trigger.click();
	await screen.getByLabelText('Your question').fill('Private draft');
	window.dispatchEvent(new Event('offline'));
	await expect.element(trigger).not.toBeInTheDocument();
	await expect.element(screen.getByRole('heading', { name: 'Current page' })).toHaveFocus();
	window.dispatchEvent(new Event('online'));
	await expect.element(trigger).toBeVisible();
	await trigger.click();
	await expect.element(screen.getByLabelText('Your question')).toHaveValue('');
});

it('rejects a stale opening and removes all triggers', async () => {
	status(false);
	const screen = await render(MobileShell, { user, available: true });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await expect
		.element(screen.getByRole('button', { name: 'Ask a question' }))
		.not.toBeInTheDocument();
	await expect
		.element(screen.getByRole('button', { name: 'Assistant', exact: true }))
		.not.toBeInTheDocument();
	expect(document.querySelector('textarea')).toBeNull();
});

it('denies management alone even with a stale positive status', async () => {
	const get = status(true);
	await render(MobileShell, {
		user: { ...user, permissions: ['assistant_settings.manage'] },
		available: true
	});
	expect(document.querySelector('textarea')).toBeNull();
	expect(get).not.toHaveBeenCalled();
});

it('aborts the pending question and discards the draft on an account change', async () => {
	status(true);
	const post = vi.spyOn(browserClient, 'POST').mockImplementation(() => new Promise(() => {}));
	const screen = await render(MobileShell, { user, available: true });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await screen.getByLabelText('Your question').fill('Private draft');
	await userEvent.keyboard('{Enter}');
	await vi.waitFor(() => expect(post).toHaveBeenCalledOnce());
	const init = post.mock.calls[0]?.[1] as unknown as { signal: AbortSignal };
	await screen.rerender({ user: { ...user, id: 'different' }, available: true });
	expect(init.signal.aborted).toBe(true);
	expect(document.querySelector('textarea')?.value).toBe('');
	expect(document.body.textContent).not.toContain('Private draft');
});

it('drops the conversation when another tab switches accounts', async () => {
	status(true);
	const screen = await render(MobileShell, { user, available: true });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await screen.getByLabelText('Your question').fill('Private draft');
	status(true, 'other');
	window.dispatchEvent(new Event('focus'));
	await expect.element(screen.getByLabelText('Your question')).not.toBeInTheDocument();
	expect(document.querySelector('textarea')).toBeNull();
});

it('fails closed when the question itself is denied', async () => {
	status(true);
	vi.spyOn(browserClient, 'POST').mockResolvedValue({
		response: new Response(null, { status: 403 }),
		error: {}
	} as unknown as Awaited<ReturnType<typeof browserClient.POST>>);
	const screen = await render(MobileShell, { user, available: true });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await screen.getByLabelText('Your question').fill('Private question');
	await userEvent.keyboard('{Enter}');
	await expect
		.element(screen.getByRole('button', { name: 'Ask a question' }))
		.not.toBeInTheDocument();
	expect(document.querySelector('textarea')).toBeNull();
});

it('keeps the Czech composer and controls in a short dark viewport', async () => {
	const originalLocale = getLocale;
	const originalRoute = appPage.route;
	try {
		overwriteGetLocale(() => 'cs');
		appPage.route = { id: '/(app)/settings' };
		document.documentElement.classList.add('dark');
		await page.viewport(568, 320);
		status(true);
		const screen = await render(MobileShell, { user, available: true });
		await screen.getByRole('button', { name: 'Položit otázku' }).click();
		const panel = screen.getByRole('dialog', { name: 'Asistent' });
		await expect.element(panel).toBeVisible();
		expect(panel.element().scrollWidth).toBe(panel.element().clientWidth);
		expect(panel.element().scrollHeight).toBe(panel.element().clientHeight);
		await expect.element(screen.getByLabelText('Vaše otázka')).toHaveFocus();
		const remove = screen.getByRole('button', { name: 'Neposílat název stránky' });
		expect(remove.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		await screen.getByRole('button', { name: 'Rozbalit asistenta' }).click();
		expect(goto).toHaveBeenCalledWith('/assistant');
	} finally {
		appPage.route = originalRoute;
		overwriteGetLocale(originalLocale);
		document.documentElement.classList.remove('dark');
	}
});
