import { page as appPage } from '$app/state';
import { afterNavigate, goto, refreshAll, type AfterNavigate } from '$app/navigation';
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
	const input = screen.getByLabelText('Your question');
	await expect.element(input).toHaveFocus();
	// The panel accepts input immediately. Only its final position depends on the entrance.
	await Promise.all(
		panel
			.element()
			.getAnimations()
			.map((animation) => animation.finished)
	);
	const bounds = panel.element().getBoundingClientRect();
	expect(bounds.width).toBe(400);
	expect(bounds.right).toBe(1416);
	expect(bounds.bottom).toBe(876);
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
		await screen.getByRole('button', { name: 'AI odpovídá přes externí službu' }).click();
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

function visitAccount(
	target: 'settings' | 'profile' | 'dashboard',
	type: 'link' | 'goto' | 'popstate' = 'link'
) {
	const from = { route: appPage.route, params: appPage.params, url: appPage.url };
	appPage.params = {};
	appPage.route = { id: `/(app)/${target}` };
	appPage.url = new URL('/' + target, 'http://localhost');
	for (const [navigate] of vi.mocked(afterNavigate).mock.calls)
		navigate({ from, type } as AfterNavigate);
}

it.each([1440, 320])(
	'revalidates before showing the original draft across account routes at %i',
	async (width) => {
		await page.viewport(width, 720);
		const get = mockStatus(true);
		const screen = await render(MobileShell, { user, status });
		await screen.getByRole('button', { name: 'Ask a question' }).click();
		const input = screen.getByLabelText('Your question');
		await input.fill('My draft');
		const original = input.element();
		const delay = Promise.withResolvers<GetResult>();
		get.mockImplementationOnce(() => delay.promise);
		visitAccount('settings');
		await expect.element(screen.getByRole('dialog')).not.toBeInTheDocument();
		expect(document.querySelector('dialog')?.open).toBe(false);
		delay.resolve({ data: user, response: new Response() } as unknown as GetResult);
		for (const target of ['profile', 'dashboard'] as const) {
			if (width === 320) await screen.getByRole('button', { name: 'Resume chat' }).click();
			await expect.element(input).toHaveValue('My draft');
			expect(input.element()).toBe(original);
			await expect.element(screen.getByRole('dialog').getByText('North Studio')).toBeVisible();
			await expect
				.element(screen.getByRole('button', { name: 'Do not send the page name' }))
				.not.toBeInTheDocument();
			visitAccount(target);
		}
		if (width === 320) await screen.getByRole('button', { name: 'Resume chat' }).click();
		await screen.getByRole('button', { name: 'Close assistant' }).click();
		visitAccount('profile', 'popstate');
		await expect.element(screen.getByRole('dialog')).not.toBeInTheDocument();
		await expect
			.element(screen.getByRole('button', { name: 'Resume chat' }))
			.not.toBeInTheDocument();
	}
);

it('does not restore a previous visit after a new enrollment denies chat', async () => {
	const get = mockStatus(true);
	const screen = await render(MobileShell, { user, status });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await screen.getByLabelText('Your question').fill('Sensitive draft');
	const delay = Promise.withResolvers<GetResult>();
	get.mockImplementationOnce(() => delay.promise);
	visitAccount('settings');
	await vi.waitFor(() => expect(get).toHaveBeenCalledTimes(4));
	mockStatus(true, user.id, otherId);
	visitAccount('profile');
	await vi.waitFor(() => expect(document.querySelector('textarea')).toBeNull());
	delay.resolve({ data: user, response: new Response() } as unknown as GetResult);
	await delay.promise;
	expect(document.querySelector('dialog')).toBeNull();
});

it.each([375, 1440])(
	'keeps a local command in the original chat from expanded mode at %i',
	async (width) => {
		await page.viewport(width, 740);
		appPage.route = { id: '/(app)/t/[tenantId]/assistant' };
		appPage.url = new URL(chatPath, 'http://localhost');
		mockStatus(true);
		const post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('Unexpected request'));
		const screen = await render(MobileShell, { user, status });
		const input = screen.getByLabelText('Your question');
		await input.fill('Open Settings');
		const original = input.element();
		await userEvent.keyboard('{Enter}');
		await vi.waitFor(() => expect(goto).toHaveBeenCalledWith('/settings'));
		visitAccount('settings', 'goto');
		if (width === 375) await screen.getByRole('button', { name: 'Resume chat' }).click();
		await expect.element(input).toHaveValue('');
		expect(input.element()).toBe(original);
		expect(post).not.toHaveBeenCalled();
	}
);

it('runs Czech navigation locally, keeps the transcript and sends no account context', async () => {
	const original = getLocale;
	try {
		overwriteGetLocale(() => 'cs');
		mockStatus(true);
		const post = vi.spyOn(browserClient, 'POST').mockImplementation(async () => {
			const response = new Response('{"delta":"Synthetic reply"}\n{"model":"Atlas"}\n');
			return { response, data: response.body } as unknown as Awaited<
				ReturnType<typeof browserClient.POST>
			>;
		});
		const screen = await render(MobileShell, { user, status });
		await screen.getByRole('button', { name: 'Položit otázku' }).click();
		const question = screen.getByLabelText('Vaše otázka');
		await question.fill('Question');
		await userEvent.keyboard('{Enter}');
		await expect.element(screen.getByText('Synthetic reply')).toBeVisible();
		await question.fill('otevři Nastavení');
		await userEvent.keyboard('{Enter}');
		await vi.waitFor(() => expect(goto).toHaveBeenCalledWith('/settings'));
		expect(post).toHaveBeenCalledOnce();
		visitAccount('settings', 'goto');
		await expect.element(screen.getByText('Synthetic reply')).toBeVisible();
		await screen.getByRole('button', { name: 'AI odpovídá přes externí službu' }).click();
		await expect
			.element(screen.getByRole('button', { name: 'Neposílat název stránky' }))
			.not.toBeInTheDocument();
		await question.fill('Second question');
		await userEvent.keyboard('{Enter}');
		await vi.waitFor(() => expect(post).toHaveBeenCalledTimes(2));
		expect(post).toHaveBeenLastCalledWith(
			'/api/v1/t/{tenantId}/assistant/help',
			expect.objectContaining({
				body: expect.objectContaining({
					expectedMembershipId,
					routeLabel: null,
					question: 'Second question'
				}),
				params: { path: { tenantId } }
			})
		);
	} finally {
		overwriteGetLocale(original);
	}
});

it('drops retained chat on an account-page policy change without renewing the grant there', async () => {
	const get = mockStatus(true);
	const screen = await render(MobileShell, { user, status });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await screen.getByLabelText('Your question').fill('Private draft');
	get.mockImplementation(
		async (path) =>
			({
				response: new Response(),
				data: path === '/api/users/me' ? user : { ...status, historyEnabled: true }
			}) as unknown as GetResult
	);
	visitAccount('settings');
	await vi.waitFor(() => expect(document.querySelector('textarea')).toBeNull());
	expect(refreshAll).not.toHaveBeenCalled();
	expect(document.body.textContent).not.toContain('Private draft');
});

it('does not wait for a delayed identity response before honoring a revoked status', async () => {
	const get = mockStatus(true);
	const screen = await render(MobileShell, { user, status });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	const delayed = Promise.withResolvers<GetResult>();
	get
		.mockImplementationOnce(() => delayed.promise)
		.mockResolvedValueOnce({
			response: new Response(null, { status: 403 })
		} as unknown as GetResult);
	visitAccount('settings');
	await vi.waitFor(() => expect(document.querySelector('textarea')).toBeNull());
	delayed.resolve({ response: new Response(), data: user } as unknown as GetResult);
	await delayed.promise;
	expect(document.querySelector('textarea')).toBeNull();
});

it('keeps focus and the mobile composer above the software keyboard on an equivalent refresh', async () => {
	await page.viewport(375, 780);
	mockStatus(true);
	const viewport = window.visualViewport!;
	const height = vi.spyOn(viewport, 'height', 'get');
	const screen = await render(MobileShell, { user, status });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	visitAccount('settings');
	await screen.getByRole('button', { name: 'Resume chat' }).click();
	const input = screen.getByLabelText('Your question');
	await input.fill('Editing');
	height.mockReturnValue(345);
	viewport.dispatchEvent(new Event('resize'));
	appPage.url = new URL(appPage.url.href);
	await screen.rerender({ user: { ...user }, status: { ...status } });
	await expect.element(input).toHaveFocus();
	await expect.element(input).toHaveValue('Editing');
	const send = screen.getByRole('button', { name: 'Ask', exact: true });
	expect(send.element().getBoundingClientRect().bottom).toBeLessThanOrEqual(345);
	expect(input.element().getBoundingClientRect().top).toBeGreaterThan(0);
});

it.each(['excluded', 'absent', 'workspace', 'membership', 'permission'])(
	'clears the retained chat on a directory or sidebar veto (%s)',
	async (reason) => {
		mockStatus(true);
		const screen = await render(MobileShell, {
			user,
			status,
			excluded: reason === 'excluded' ? tenantId : undefined,
			destinations: reason === 'absent' ? [] : [{ tenantId, name: 'North Studio' }],
			navigation: {
				tenantId: reason === 'workspace' ? otherId : tenantId,
				membershipId: reason === 'membership' ? otherId : expectedMembershipId,
				permissions: reason === 'permission' ? [] : ['assistant.use'],
				name: 'North Studio',
				canManageMembers: false,
				isOwner: false
			}
		});
		await screen.getByRole('button', { name: 'Ask a question' }).click();
		await screen.getByLabelText('Your question').fill('Sensitive draft');
		visitAccount('profile');
		await vi.waitFor(() => expect(document.querySelector('dialog')).toBeNull());
	}
);

it('reserves space below the page for a phone resume button with a long workspace label', async () => {
	await page.viewport(320, 650);
	mockStatus(true);
	const screen = await render(MobileShell, {
		user,
		status,
		destinations: [{ tenantId, name: 'Long workspace name '.repeat(5) }]
	});
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	await expect.element(screen.getByLabelText('Your question')).toHaveFocus();
	visitAccount('settings');
	const button = screen.getByRole('button', { name: 'Resume chat' });
	await expect.element(button).toBeVisible();
	const bounds = button.element().getBoundingClientRect();
	const main = document.getElementById('main-content')!;
	expect(bounds.top).toBeGreaterThanOrEqual(main.getBoundingClientRect().bottom);
	expect(bounds.right).toBeLessThanOrEqual(320);
	expect(bounds.bottom).toBeLessThanOrEqual(650);
	expect(bounds.height).toBeGreaterThanOrEqual(44);
	expect(document.documentElement.scrollWidth).toBe(320);
});

it('uncovers a Settings field on Tab and resumes the same desktop draft', async ({
	onTestFinished
}) => {
	document.documentElement.dataset.palette = 'iris';
	onTestFinished(() => {
		delete document.documentElement.dataset.palette;
	});
	await page.viewport(1280, 720);
	const get = mockStatus(true);
	const screen = await render(MobileShell, { user, status, settingsForm: true });
	const button = (name: string) => screen.getByRole('button', { name, exact: true });
	await button('Ask a question').click();
	const input = screen.getByLabelText('Your question');
	await input.fill('My unsent draft');
	visitAccount('settings');
	await expect.element(input).toHaveValue('My unsent draft');
	const original = input.element();
	const panel = screen.getByRole('dialog', { name: 'Assistant' });
	const password = document.getElementById('currentPassword')!;
	const field = password.getBoundingClientRect();
	const chat = panel.element().getBoundingClientRect();
	expect(field.right).toBeGreaterThan(chat.left);
	expect(field.bottom).toBeGreaterThan(chat.top);
	expect(field.top).toBeLessThan(chat.bottom);
	const choices = document.querySelectorAll<HTMLInputElement>('input[type=radio]:checked');
	choices[choices.length - 1]!.focus();
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
		await page.screenshot({ path: '../../../../test-results/workspace/settings-overlap.png' });
	}
	await expect.element(panel).toBeVisible();
	await userEvent.keyboard('{Tab}');
	const resume = button('Resume chat');
	await expect.element(resume).toBeVisible();
	expect(document.activeElement).toBe(password);
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
		await page.screenshot({ path: '../../../../test-results/workspace/settings-reveal.png' });
	}
	expect(document.elementFromPoint(field.right - 8, field.top + 8)).toBe(password);
	await expect.element(panel).not.toBeInTheDocument();
	get.mockClear();
	await resume.click();
	await expect.element(input).toHaveFocus();
	expect(input.element()).toBe(original);
	expect(get).toHaveBeenCalledWith('/api/users/me', expect.anything());
	await button('Minimize chat').click();
	await expect.element(resume).toHaveFocus();
	await userEvent.keyboard('{Enter}');
	await expect.element(input).toHaveValue('My unsent draft');
	await button('Close assistant').click();
	await expect.element(resume).not.toBeInTheDocument();
	expect(goto).not.toHaveBeenCalled();
});

it('keeps the desktop panel open when a previously focused field scrolls behind it', async () => {
	await page.viewport(1280, 850);
	mockStatus(true);
	const screen = await render(MobileShell, { user, status, settingsForm: true });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	visitAccount('settings');
	const panel = screen.getByRole('dialog', { name: 'Assistant' });
	await expect.element(panel).toBeVisible();
	const field = screen.getByLabelText('Current Password');
	const main = document.getElementById('main-content')!;
	const scroll = (top: number) =>
		new Promise<void>((resolve) => {
			main.addEventListener('scroll', () => requestAnimationFrame(() => resolve()), { once: true });
			main.scrollTop = top;
		});
	await scroll(120);
	const chat = panel.element().getBoundingClientRect();
	expect(field.element().getBoundingClientRect().bottom).toBeLessThan(chat.top);
	await field.click();
	await expect.element(field).toHaveFocus();
	await new Promise(requestAnimationFrame);
	await scroll(0);
	const bounds = field.element().getBoundingClientRect();
	expect(bounds.right).toBeGreaterThan(chat.left);
	expect(bounds.bottom).toBeGreaterThan(chat.top);
	expect(document.querySelector('dialog')?.open).toBe(true);
});

it('leaves a restored expanded chat as an open panel even after minimizing earlier', async () => {
	mockStatus(true);
	const screen = await render(MobileShell, { user, status });
	await screen.getByRole('button', { name: 'Ask a question' }).click();
	const input = screen.getByLabelText('Your question');
	await input.fill('My draft');
	await screen.getByRole('button', { name: 'Minimize chat' }).click();
	await expect.element(screen.getByRole('button', { name: 'Resume chat' })).toBeVisible();
	appPage.route = { id: '/(app)/t/[tenantId]/assistant' };
	appPage.url = new URL(chatPath, 'http://localhost');
	await expect.element(input).toHaveValue('My draft');
	visitAccount('settings');
	await expect.element(screen.getByRole('button', { name: 'Minimize chat' })).toBeVisible();
	await expect.element(input).toHaveValue('My draft');
});
