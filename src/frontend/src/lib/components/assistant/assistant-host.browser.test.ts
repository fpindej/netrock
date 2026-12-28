import { page as appPage } from '$app/state';
import { afterNavigate, goto, type AfterNavigate } from '$app/navigation';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { beforeEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import type { AssistantStatus } from '#lib/types';
import { workspace } from './test-fixtures/workspace';
import { MOCK_USER } from '../../../test-utils';
import MobileShell from '../layout/test-fixtures/MobileShell.svelte';
import '../../../styles/index.css';

// SvelteKit keeps the layout mounted and updates page state on client navigation.
vi.mock('$app/state', async () => {
	const { fromStore, writable } = await import('svelte/store');
	const params = fromStore(writable({}));
	const route = fromStore(writable({ id: '' }));
	const url = fromStore(writable(new URL('http://localhost/')));
	return {
		page: {
			data: {},
			get params() {
				return params.current;
			},
			set params(value) {
				params.current = value;
			},
			get route() {
				return route.current;
			},
			set route(value) {
				route.current = value;
			},
			get url() {
				return url.current;
			},
			set url(value) {
				url.current = value;
			}
		}
	};
});

const user = {
	...MOCK_USER,
	roles: ['User'],
	permissions: [],
	hasAvatar: false,
	hasPassword: true,
	twoFactorEnabled: false,
	linkedProviders: []
};
const { tenantId, expectedMembershipId } = workspace;
const otherId = '00000000-0000-0000-0000-00000000000d';
const workspacePath = '/t/' + tenantId;
const chatPath = workspacePath + '/assistant';
const status: AssistantStatus = {
	isAvailable: true,
	membershipId: expectedMembershipId,
	provider: 'Gateway',
	model: 'Atlas',
	models: { Gateway: ['Atlas'] },
	platformKeyRevisions: { Gateway: '00000000-0000-0000-0000-000000000001' },
	usedToday: 0,
	userLimit: 20,
	sharedLimitReached: false,
	historyEnabled: false
};
type GetResult = Awaited<ReturnType<typeof browserClient.GET>>;
function mockStatus(
	isAvailable: boolean,
	id: string = user.id,
	membershipId = expectedMembershipId
) {
	return vi.spyOn(browserClient, 'GET').mockImplementation(
		async (path) =>
			({
				response: new Response(),
				data: path === '/api/users/me' ? { ...user, id } : { ...status, membershipId, isAvailable }
			}) as unknown as GetResult
	);
}

beforeEach(async () => {
	vi.clearAllMocks();
	appPage.route = { id: '/(app)/t/[tenantId]' };
	appPage.params = { tenantId };
	appPage.url = new URL(workspacePath, 'http://localhost');
	await page.viewport(1440, 900);
});

it('opens one desktop panel from either trigger, restores focus and keeps the draft', async () => {
	const get = mockStatus(true);
	const screen = await render(MobileShell, { user, status });
	const trigger = screen.getByRole('button', { name: 'Ask a question' });
	await trigger.click();
	const panel = screen.getByRole('dialog', { name: 'Assistant' });
	await expect.element(panel).toBeVisible();
	expect(get).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/assistant/status',
		expect.objectContaining({ params: { path: { tenantId } }, cache: 'no-store' })
	);
	expect(get).toHaveBeenCalledWith('/api/users/me', expect.objectContaining({ cache: 'no-store' }));
	expect(get).not.toHaveBeenCalledWith(
		expect.stringMatching(/^\/api\/v1\/assistant\//),
		expect.anything()
	);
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
	mockStatus(true);
	const screen = await render(MobileShell, { user, status });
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
	mockStatus(true);
	const screen = await render(MobileShell, { user, status });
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
	mockStatus(false);
	const screen = await render(MobileShell, { user, status });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await expect
		.element(screen.getByRole('button', { name: 'Ask a question' }))
		.not.toBeInTheDocument();
	await expect
		.element(screen.getByRole('button', { name: 'Assistant', exact: true }))
		.not.toBeInTheDocument();
	expect(document.querySelector('textarea')).toBeNull();
});

it.each(['tenant', 'membership'])(
	'hides chat without a %s even with stale positive status and platform permissions',
	async (missing) => {
		if (missing === 'tenant') {
			appPage.params = {};
			appPage.route = { id: '/(app)/dashboard' };
			appPage.url = new URL('http://localhost/dashboard');
		}
		const get = mockStatus(true);
		const screen = await render(MobileShell, {
			user: { ...user, permissions: ['assistant_settings.manage', 'assistant.use'] },
			status: missing === 'tenant' ? status : { ...status, membershipId: null }
		});
		await expect
			.element(screen.getByRole('button', { name: 'Assistant', exact: true }))
			.not.toBeInTheDocument();
		await expect
			.element(screen.getByRole('button', { name: 'Ask a question' }))
			.not.toBeInTheDocument();
		expect(document.querySelector('textarea')).toBeNull();
		expect(get).not.toHaveBeenCalled();
	}
);

it.each(['account', 'workspace', 'membership'])(
	'aborts the pending question and discards the draft on a change of %s',
	async (change) => {
		mockStatus(true);
		const post = vi.spyOn(browserClient, 'POST').mockImplementation(() => new Promise(() => {}));
		const screen = await render(MobileShell, { user, status });
		await screen.getByRole('button', { name: 'Ask a question' }).click();
		await screen.getByLabelText('Your question').fill('Private draft');
		await userEvent.keyboard('{Enter}');
		await vi.waitFor(() => expect(post).toHaveBeenCalledOnce());
		const init = post.mock.calls[0]?.[1] as unknown as { signal: AbortSignal };
		expect(post).toHaveBeenCalledWith(
			'/api/v1/t/{tenantId}/assistant/help',
			expect.objectContaining({
				params: { path: { tenantId } },
				body: expect.objectContaining({ expectedMembershipId, routeLabel: 'Workspace' })
			})
		);
		if (change === 'workspace') appPage.params = { tenantId: otherId };
		await screen.rerender({
			user: change === 'account' ? { ...user, id: otherId } : user,
			status: change === 'membership' ? { ...status, membershipId: otherId } : status
		});
		expect(init.signal.aborted).toBe(true);
		expect(document.querySelector('textarea')?.value).toBe('');
		expect(document.body.textContent).not.toContain('Private draft');
	}
);

it.each(['account', 'membership'])(
	'drops the conversation on focus after a change of %s',
	async (change) => {
		mockStatus(true);
		const screen = await render(MobileShell, { user, status });
		await screen.getByRole('button', { name: 'Ask a question' }).click();
		await screen.getByLabelText('Your question').fill('Private draft');
		mockStatus(
			true,
			change === 'account' ? otherId : user.id,
			change === 'membership' ? otherId : expectedMembershipId
		);
		window.dispatchEvent(new Event('focus'));
		await expect.element(screen.getByLabelText('Your question')).not.toBeInTheDocument();
		expect(document.querySelector('textarea')).toBeNull();
	}
);

it('fails closed when the question itself is denied', async () => {
	mockStatus(true);
	vi.spyOn(browserClient, 'POST').mockResolvedValue({
		response: new Response(null, { status: 403 }),
		error: {}
	} as unknown as Awaited<ReturnType<typeof browserClient.POST>>);
	const screen = await render(MobileShell, { user, status });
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
	try {
		overwriteGetLocale(() => 'cs');
		document.documentElement.classList.add('dark');
		await page.viewport(568, 320);
		mockStatus(true);
		const screen = await render(MobileShell, { user, status });
		await screen.getByRole('button', { name: 'Položit otázku' }).click();
		const panel = screen.getByRole('dialog', { name: 'Asistent' });
		await expect.element(panel).toBeVisible();
		expect(panel.element().scrollWidth).toBe(panel.element().clientWidth);
		expect(panel.element().scrollHeight).toBe(panel.element().clientHeight);
		await expect.element(screen.getByLabelText('Vaše otázka')).toHaveFocus();
		const remove = screen.getByRole('button', { name: 'Neposílat název stránky' });
		expect(remove.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		await screen.getByRole('button', { name: 'Rozbalit asistenta' }).click();
		expect(goto).toHaveBeenCalledWith(chatPath);
	} finally {
		overwriteGetLocale(originalLocale);
		document.documentElement.classList.remove('dark');
	}
});

it.each([1440, 375])('keeps the expanded chat inside the shell at %i px', async (width) => {
	const original = { route: appPage.route, url: appPage.url };
	try {
		await page.viewport(width, 800);
		mockStatus(true);
		const screen = await render(MobileShell, { user, status });
		await screen.getByRole('button', { name: 'Ask a question' }).click();
		const input = screen.getByLabelText('Your question');
		await input.fill('My draft');
		const composer = input.element();
		await screen.getByRole('button', { name: 'Expand assistant' }).click();
		expect(goto).toHaveBeenCalledWith(chatPath);
		async function openTab() {
			const from = { route: appPage.route, url: appPage.url, params: appPage.params };
			appPage.route = { id: '/(app)/t/[tenantId]/assistant' };
			appPage.url = new URL(chatPath, 'http://localhost');
			await expect.element(screen.getByRole('dialog', { name: 'Assistant' })).toBeVisible();
			document.getElementById('main-content')?.focus();
			for (const [onNavigate] of vi.mocked(afterNavigate).mock.calls) {
				onNavigate({ from } as AfterNavigate);
			}
			await expect.element(input).toHaveFocus();
		}
		await openTab();
		const panel = screen.getByRole('dialog', { name: 'Assistant' });
		await expect
			.element(screen.getByRole('button', { name: 'Expand assistant' }))
			.not.toBeInTheDocument();
		expect(panel.element().matches(':modal')).toBe(false);
		expect(getComputedStyle(panel.element()).position).toBe('static');
		expect(input.element()).toBe(composer);
		const link = screen.getByRole('link', { name: 'Assistant', exact: true });
		if (width > 768) {
			await expect.element(link).toHaveAttribute('aria-current', 'page');
			expect(panel.element().getBoundingClientRect().left).toBeGreaterThan(
				link.element().getBoundingClientRect().right
			);
		} else {
			await expect
				.element(screen.getByRole('button', { name: 'Toggle sidebar' }).first())
				.toBeVisible();
		}
		appPage.route = { id: '/(app)/t/[tenantId]' };
		const source = new URL(workspacePath + '?view=overview', 'http://localhost');
		appPage.url = source;
		await expect.element(panel).not.toBeInTheDocument();
		if (width > 768) await expect.element(link).toHaveAttribute('href', chatPath);
		await openTab();
		await expect.element(input).toHaveValue('My draft');
		await screen.getByRole('button', { name: 'Close assistant' }).click();
		expect(goto).toHaveBeenLastCalledWith(source, { replace: true });
	} finally {
		appPage.route = original.route;
		appPage.url = original.url;
	}
});

it('closes an expanded chat in its own workspace when navigation came from a different one', async () => {
	appPage.route = { id: '/(app)/t/[tenantId]/assistant' };
	appPage.url = new URL(chatPath, 'http://localhost');
	mockStatus(true);
	const screen = await render(MobileShell, { user, status });
	const from = {
		route: { id: '/(app)/t/[tenantId]' },
		params: { tenantId: otherId },
		url: new URL('http://localhost/t/' + otherId)
	};
	for (const [onNavigate] of vi.mocked(afterNavigate).mock.calls) {
		onNavigate({ from } as AfterNavigate);
	}
	await expect.element(screen.getByLabelText('Your question')).toHaveFocus();
	await screen.getByRole('button', { name: 'Close assistant' }).click();
	expect(goto).toHaveBeenLastCalledWith(workspacePath, { replace: true });
});

it('removes the workspace tab and its draft when access is revoked', async () => {
	const original = { route: appPage.route, url: appPage.url };
	try {
		appPage.route = { id: '/(app)/t/[tenantId]/assistant' };
		appPage.url = new URL(chatPath, 'http://localhost');
		mockStatus(true);
		const screen = await render(MobileShell, { user, status });
		await screen.getByLabelText('Your question').fill('Private draft');
		mockStatus(false);
		window.dispatchEvent(new Event('focus'));
		await expect
			.element(screen.getByRole('link', { name: 'Assistant', exact: true }))
			.not.toBeInTheDocument();
		expect(document.querySelector('textarea')).toBeNull();
		expect(goto).toHaveBeenLastCalledWith(workspacePath, { replace: true });
	} finally {
		appPage.route = original.route;
		appPage.url = original.url;
	}
});
