import axe from 'axe-core';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { page as route } from '$app/state';
import { goto, refreshAll } from '$app/navigation';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import type { AssistantConversation, AssistantStatus, User } from '#lib/types';
import { workspace as scope } from '../../lib/components/assistant/test-fixtures/workspace';
import AssistantConversations from '../../lib/components/assistant/AssistantConversations.svelte';
import { AssistantHelp } from '#lib/components/assistant';
import Workspace from './test-fixtures/Workspace.svelte';
import '../../styles/index.css';

const client = vi.hoisted(() => ({ GET: vi.fn(), POST: vi.fn(), PATCH: vi.fn(), DELETE: vi.fn() }));
vi.mock('#lib/api/client.ts', () => ({ browserClient: client }));

const user: User = {
	id: '00000000-0000-0000-0000-000000000001',
	firstName: 'Ada',
	lastName: 'Example',
	email: 'ada@example.com',
	username: 'ada@example.com',
	roles: ['Member'],
	permissions: [],
	hasAvatar: false,
	emailConfirmed: true,
	twoFactorEnabled: true,
	hasPassword: true,
	linkedProviders: []
};
const { tenantId, expectedMembershipId } = scope;
const workspace = {
	tenantId,
	name: 'North Studio',
	membershipId: expectedMembershipId,
	isOwner: false,
	canManageMembers: false,
	permissions: ['assistant.use', 'assistant.history', 'assistant.personal_keys']
};
const status: AssistantStatus = {
	membershipId: expectedMembershipId,
	isAvailable: true,
	provider: 'Anthropic',
	model: 'Sonnet',
	models: { Anthropic: ['Sonnet'], Gateway: ['Atlas'] },
	platformKeyRevisions: {
		Gateway: '00000000-0000-0000-0000-000000000001',
		Anthropic: '00000000-0000-0000-0000-000000000005'
	},
	workspaceModels: { Gateway: ['Atlas'] },
	workspaceKeyRevisions: { Gateway: '00000000-0000-0000-0000-000000000004' },
	personalModels: { Gateway: ['Atlas'] },
	historyEnabled: true,
	sharedLimitReached: false,
	userLimit: 20,
	usedToday: 4
};
const base = '/api/v1/t/{tenantId}/assistant/';
const list = base + 'history/{expectedMembershipId}';
const detail = list + '/{id}';
const help = base + 'help';
const revision = '00000000-0000-0000-0000-000000000002';
const id = '00000000-0000-0000-0000-000000000003';
const date = '2026-04-14T08:30:00Z';
const emptyChat = {
	id: '00000000-0000-0000-0000-000000000006',
	title: '',
	updatedAt: date,
	turnCount: 0,
	turns: [],
	model: null,
	provider: null,
	personal: false
} satisfies AssistantConversation;
const answer =
	'Open Settings, then select Two-factor authentication. Save your recovery codes somewhere private.';
const originalLocale = getLocale;
const originalRoute = route.route;
const originalUrl = route.url;
const originalParams = route.params;

function chat(title: string, index: number): AssistantConversation {
	return {
		id: id.slice(0, -1) + String(index + 3),
		title,
		updatedAt: date,
		turnCount: 1,
		model: 'Atlas',
		provider: 'Gateway',
		personal: index !== 1,
		...(index === 1
			? {
					fundingSource: 'Workspace' as const,
					credentialRevision: '00000000-0000-0000-0000-000000000009'
				}
			: {}),
		turns: [
			{
				question: 'How do I protect my account?',
				answer,
				provider: 'Gateway',
				model: 'Atlas',
				createdAt: date
			}
		]
	};
}

function fixture(keys = true, account = user, catalog = status) {
	const rows = ['Protecting my account', 'Recent sign-ins', 'Changing my profile photo'].map(chat);
	const ok = (data: unknown) => ({ data, response: new Response() });
	client.GET.mockImplementation(
		async (path: string, init?: { params?: { path: { id: string } } }) => {
			switch (path) {
				case '/api/v1/t/{tenantId}/authority':
					return ok(workspace);
				case '/api/users/me':
					return ok(account);
				case base + 'status':
					return ok(catalog);
				case base + 'personal-keys':
					return ok({
						allowed: true,
						keys: keys
							? Object.keys(catalog.personalModels ?? {}).map((provider) => ({
									provider,
									revision,
									usable: true
								}))
							: []
					});
				case list:
					return ok({ retentionDays: 30, conversations: structuredClone(rows) });
				case detail:
					return ok(rows.find((row) => row.id === init?.params?.path.id));
				default:
					throw new Error('Unexpected request ' + path);
			}
		}
	);
	client.POST.mockImplementation(async (path: string) => {
		if (path === list) return ok(emptyChat);
		if (path !== help) throw new Error('Unexpected POST ' + path);
		const response = new Response(
			JSON.stringify({ delta: answer }) +
				'\n' +
				JSON.stringify({ provider: 'Gateway', model: 'Atlas' }) +
				'\n'
		);
		return { data: response.body, response };
	});
	client.PATCH.mockImplementation(async (_path: string, { body }: { body: { title: string } }) => {
		rows[0]!.title = body.title;
		return { response: new Response(null, { status: 204 }) };
	});
	client.DELETE.mockResolvedValue({ response: new Response(null, { status: 204 }) });
}

beforeEach(() => {
	document.documentElement.dataset.palette = 'pine';
	vi.setSystemTime(new Date(2026, 3, 14, 10));
	route.route = { id: '/(app)/t/[tenantId]' };
	route.params = { tenantId };
	route.url = new URL('http://localhost/t/' + tenantId);
	overwriteGetLocale(() => 'en');
	vi.clearAllMocks();
});
afterEach(() => {
	vi.useRealTimers();
	overwriteGetLocale(originalLocale);
	route.route = originalRoute;
	route.url = originalUrl;
	route.params = originalParams;
	document.documentElement.classList.remove('dark');
	delete document.documentElement.dataset.palette;
	for (const request of Object.values(client)) {
		expect(request.mock.calls.some(([path]) => path.startsWith('/api/v1/assistant/'))).toBe(false);
	}
});

function renderWorkspace(account = user, catalog = status) {
	return render(Workspace, {
		user: account,
		workspace,
		destinations: [workspace],
		assistantAvailable: true,
		assistantStatus: catalog
	});
}

async function show(keys = true, width = 1440, account = user, catalog = status) {
	await page.viewport(width, width === 1440 ? 900 : 740);
	fixture(keys, account, catalog);
	const screen = await renderWorkspace(account, catalog);
	const button = (name: string) => screen.getByRole('button', { name, exact: true });
	await button(m.assistant_help_open()).click();
	const chats = button(m.assistant_chat_history());
	await expect.element(chats).toBeEnabled();
	const ask = async (text: string) => {
		await screen.getByLabelText(m.assistant_help_questionLabel()).fill(text);
		await userEvent.keyboard('{Enter}');
	};
	return {
		screen,
		button,
		chats,
		ask,
		model: screen.getByLabelText(m.admin_assistant_modelLabel(), { exact: true })
	};
}

async function capture(name: string) {
	const dialog = page.getByRole('dialog').element();
	expect(dialog.scrollWidth).toBe(dialog.clientWidth);
	expect(dialog.scrollHeight).toBe(dialog.clientHeight);
	// Measure the settled menu, including contrast after the opening animation.
	await document.fonts.ready;
	await Promise.allSettled(
		document
			.getAnimations()
			.filter((a) => a.effect?.getComputedTiming().endTime !== Infinity)
			.map((a) => a.finished)
	);
	if (innerWidth === 375) {
		const { violations } = await axe.run(dialog);
		expect(violations.map((v) => [v.id, v.nodes.map((n) => n.target)])).toEqual([]);
	}
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
		await page.screenshot({ path: '../../../test-results/workspace/' + name + '.png' });
	}
}

it('creates a saved chat, selects a personal source and pins it after the first reply', async () => {
	const { screen, chats, button, model, ask } = await show();
	await chats.click();
	await button('New saved chat').click();
	const composer = screen.getByLabelText(m.assistant_help_questionLabel());
	await expect.element(composer).toHaveFocus();
	await expect.element(screen.getByText('Saved chat', { exact: true })).toBeVisible();
	await model.click();
	await screen.getByRole('option', { name: /My key/ }).click();
	await ask('Where do I set up 2FA?');
	expect(client.POST).toHaveBeenCalledOnce();
	await button(m.assistant_model_charge()).click();
	await expect.element(screen.getByText(answer)).toBeVisible();
	expect(client.GET).toHaveBeenCalledWith(
		base + 'personal-keys',
		expect.objectContaining({ params: { path: { tenantId } }, cache: 'no-store' })
	);
	expect(client.GET).toHaveBeenCalledWith(
		list,
		expect.objectContaining({ params: { path: scope }, cache: 'no-store' })
	);
	expect(client.POST).toHaveBeenNthCalledWith(
		1,
		list,
		expect.objectContaining({ params: { path: scope }, signal: expect.any(AbortSignal) })
	);
	expect(client.POST).toHaveBeenNthCalledWith(
		2,
		help,
		expect.objectContaining({
			params: { path: { tenantId } },
			body: {
				expectedMembershipId,
				locale: 'en',
				routeLabel: 'Workspace',
				question: 'Where do I set up 2FA?',
				provider: 'Gateway',
				model: 'Atlas',
				fundingSource: 'Personal',
				credentialRevision: revision,
				conversationId: emptyChat.id
			}
		})
	);
	await expect.element(model).toBeDisabled();
	await chats.click();
	await button('New temporary chat').click();
	await expect.element(composer).toHaveFocus();
	await expect.element(model).toBeEnabled();
	await expect.element(screen.getByText(answer)).not.toBeInTheDocument();
	await model.click();
	await screen.getByRole('option', { name: /Atlas Gateway Platform key/ }).click();
	await ask('Which page has my settings?');
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledTimes(3));
	const body = client.POST.mock.calls[2]![1].body;
	expect(body).toMatchObject({
		expectedMembershipId,
		model: 'Atlas',
		provider: 'Gateway',
		fundingSource: 'Platform',
		credentialRevision: status.platformKeyRevisions!.Gateway
	});
	expect(body).not.toHaveProperty('personalKeyRevision');
	expect(body).not.toHaveProperty('conversationId');
});

it('lets the member change the platform default to the exact workspace connection', async () => {
	const { screen, model, ask, button } = await show();
	await expect.poll(() => model.element().textContent).toContain('Platform key');
	await model.click();
	await screen.getByRole('option', { name: /Atlas Gateway Workspace key/ }).click();
	await ask('How can I sign in?');
	expect(client.POST).not.toHaveBeenCalled();
	await button(m.assistant_model_workspaceCharge()).click();
	await expect.element(screen.getByText(answer)).toBeVisible();
	expect(client.POST).toHaveBeenCalledOnce();
	expect(client.POST.mock.calls[0]![1].body).toMatchObject({
		expectedMembershipId,
		fundingSource: 'Workspace',
		model: 'Atlas',
		provider: 'Gateway',
		credentialRevision: status.workspaceKeyRevisions!.Gateway
	});
});

it('requires explicit consent once to resume a workspace chat after a rotation', async () => {
	const { screen, chats, model, button, ask } = await show();
	await chats.click();
	await screen.getByText('Recent sign-ins', { exact: true }).click();
	await expect.element(model).toBeDisabled();
	await ask('Check access');
	expect(client.POST).not.toHaveBeenCalled();
	await button('Use current key').click();
	await ask('First question');
	await button(m.assistant_model_workspaceCharge()).click();
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
	expect(client.POST.mock.calls[0]![1].body).toMatchObject({
		fundingSource: 'Workspace',
		provider: 'Gateway',
		model: 'Atlas',
		previousCredentialRevision: '00000000-0000-0000-0000-000000000009',
		credentialRevision: status.workspaceKeyRevisions!.Gateway
	});
	await expect.element(screen.getByLabelText(m.assistant_help_questionLabel())).toHaveValue('');
	await ask('Second question');
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledTimes(2));
	expect(client.POST.mock.calls[1]![1].body).not.toHaveProperty('previousCredentialRevision');
});

it('asks again if the workspace key changes after a reply and again before sending', async () => {
	fixture();
	const screen = await render(AssistantHelp, { workspace: scope, status });
	const button = (name: string) => screen.getByRole('button', { name, exact: true });
	const composer = screen.getByLabelText(m.assistant_help_questionLabel());
	const rotate = (Gateway: string) =>
		screen.rerender({ status: { ...status, workspaceKeyRevisions: { Gateway } } });
	await button(m.assistant_chat_history()).click();
	await screen.getByText('Recent sign-ins', { exact: true }).click();
	await button('Use current key').click();
	await composer.fill('First question');
	await userEvent.keyboard('{Enter}');
	expect(client.POST).not.toHaveBeenCalled();
	await button(m.assistant_model_workspaceCharge()).click();
	await expect.element(composer).toHaveValue('');

	await rotate('00000000-0000-0000-0000-000000000007');
	await button('Use current key').click();
	const latest = '00000000-0000-0000-0000-000000000008';
	await rotate(latest);
	await composer.fill('Second question');
	await userEvent.keyboard('{Enter}');
	expect(client.POST).toHaveBeenCalledOnce();
	await button('Use current key').click();
	await composer.click();
	await userEvent.keyboard('{Enter}');
	expect(client.POST).toHaveBeenCalledOnce();
	await button(m.assistant_model_workspaceCharge()).click();
	await expect.element(composer).toHaveValue('');
	expect(client.POST).toHaveBeenCalledTimes(2);
	expect(client.POST.mock.calls[1]![1].body).toMatchObject({
		fundingSource: 'Workspace',
		previousCredentialRevision: status.workspaceKeyRevisions!.Gateway,
		credentialRevision: latest
	});
});

it('does not retry a cancelled credential change before reloading the saved chat', async () => {
	const { screen, chats, button, ask } = await show();
	await chats.click();
	await screen.getByText('Recent sign-ins', { exact: true }).click();
	await button('Use current key').click();
	client.POST.mockImplementationOnce(
		(_path: string, init: { signal: AbortSignal }) =>
			new Promise((_resolve, reject) =>
				init.signal.addEventListener('abort', () => reject(init.signal.reason))
			)
	);
	await ask('Check access');
	await button(m.assistant_model_workspaceCharge()).click();
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
	await button('Cancel').click();
	await expect.element(screen.getByText(m.assistant_chat_reopen())).toBeVisible();
	await expect.element(button('Try again')).not.toBeInTheDocument();
	await ask('Check access');
	expect(client.POST).toHaveBeenCalledOnce();
});

it('renames and reopens a chat, then clears the active transcript only on confirmed deletion', async () => {
	const { screen, chats, button, model } = await show();
	await chats.click();
	await button('Rename Protecting my account').click();
	const input = screen.getByLabelText('Rename Protecting my account');
	await input.fill('   ');
	await expect.element(button('Save')).toBeDisabled();
	await input.fill('  Account security  ');
	await button('Save').click();
	const params = { path: { ...scope, id } };
	await screen.getByText('Account security', { exact: true }).click();
	await expect.element(screen.getByText(answer)).toBeVisible();
	expect(client.PATCH).toHaveBeenCalledWith(
		detail,
		expect.objectContaining({ params, body: { title: 'Account security' } })
	);
	expect(client.GET).toHaveBeenCalledWith(
		detail,
		expect.objectContaining({ params, cache: 'no-store' })
	);
	await expect.element(model).toBeDisabled();
	await chats.click();
	await button('Delete Account security').click();
	await button('Cancel').click();
	expect(client.DELETE).not.toHaveBeenCalled();
	await button('Delete Account security').click();
	await button('Delete chat').click();
	await expect.element(model).toBeEnabled();
	expect(client.DELETE).toHaveBeenCalledWith(detail, expect.objectContaining({ params }));
	await expect.element(screen.getByText(answer)).not.toBeInTheDocument();
});

it('does not silently use the same deployment model when a personal key is missing', async () => {
	const { screen, chats, model, ask } = await show(false);
	await chats.click();
	await screen.getByText('Protecting my account', { exact: true }).click();
	await expect.element(screen.getByText(answer)).toBeVisible();
	await expect.element(model).toBeDisabled();
	await ask('What else should I check?');
	await expect
		.element(screen.getByRole('alert'))
		.toHaveTextContent(m.assistant_chat_connectionUnavailable());
	expect(client.POST).not.toHaveBeenCalled();
});

it('handles local navigation and blocked destinations without submitting a question', async () => {
	const { screen, ask } = await show();
	await ask('Open Users');
	await expect.element(screen.getByRole('alert')).toHaveTextContent(m.assistant_nav_unknown());
	expect(goto).not.toHaveBeenCalled();
	await ask('Open Settings');
	await vi.waitFor(() => expect(goto).toHaveBeenCalledWith('/settings'));
	await screen.getByRole('button', { name: m.assistant_help_open() }).click();
	await expect.element(screen.getByLabelText(m.assistant_help_questionLabel())).toHaveValue('');
	await expect.element(screen.getByRole('alert')).not.toBeInTheDocument();
	expect(client.POST).not.toHaveBeenCalled();
});

it.each(['Open jobs', 'Inspect jobs'])(
	'keeps “%s” local and checks platform jobs access',
	async (command) => {
		const member = await show();
		await member.ask(command);
		await expect
			.element(member.screen.getByRole('alert'))
			.toHaveTextContent(m.assistant_nav_unknown());
		expect(goto).not.toHaveBeenCalled();
		member.screen.unmount();

		const operator = await show(true, 1440, { ...user, permissions: ['jobs.view'] });
		await operator.ask(command);
		await vi.waitFor(() => expect(goto).toHaveBeenCalledWith('/admin/jobs'));
		expect(client.POST).not.toHaveBeenCalled();
		expect(client.GET.mock.calls.some(([path]) => path.includes('/jobs'))).toBe(false);
	}
);

it('clears saved turns when local history access is revoked while chat stays enabled', async () => {
	const { screen, chats } = await show();
	await chats.click();
	await screen.getByText('Protecting my account', { exact: true }).click();
	await expect.element(screen.getByText(answer)).toBeVisible();
	client.GET.mockImplementation(async (path: string) => ({
		response: new Response(),
		data: path === '/api/users/me' ? user : { ...status, historyEnabled: false }
	}));
	window.dispatchEvent(new Event('focus'));
	await expect.element(screen.getByText(answer)).not.toBeInTheDocument();
	expect(document.body.textContent).not.toContain('How do I protect my account?');
	expect(client.POST).not.toHaveBeenCalled();
});

it.each([1440, 375, 320])(
	'keeps chat history and a reopened conversation usable at %i px',
	async (width) => {
		if (width === 320) {
			overwriteGetLocale(() => 'cs');
			document.documentElement.classList.add('dark');
		}
		const { screen, chats, model } = await show(true, width);
		await chats.click();
		const title = screen.getByText('Protecting my account', { exact: true });
		await expect.element(title).toBeVisible();
		await capture('saved-history-' + width);
		await title.click();
		await expect.element(screen.getByText(answer)).toBeVisible();
		await expect.element(model).toBeDisabled();
		await capture('saved-conversation-' + width);
	}
);

it('keeps the answer and composer reachable in a short landscape workspace', async () => {
	await page.viewport(568, 320);
	overwriteGetLocale(() => 'cs');
	document.documentElement.classList.add('dark');
	route.route = { id: '/(app)/t/[tenantId]/assistant' };
	route.url = new URL('http://localhost/t/' + tenantId + '/assistant');
	fixture();
	const screen = await renderWorkspace();
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	await input.fill('a'.repeat(850));
	const transcript = document.getElementById('assistant-help-hint')!.parentElement!;
	expect(transcript.clientHeight).toBeGreaterThanOrEqual(160);
	await screen.getByRole('combobox', { name: m.admin_assistant_modelLabel() }).click();
	await screen.getByRole('option', { name: new RegExp(m.assistant_chat_workspace()) }).click();
	await input.fill('Question');
	await userEvent.keyboard('{Enter}');
	await screen.getByRole('button', { name: m.assistant_model_workspaceCharge() }).click();
	const reply = screen.getByText(answer);
	await expect.element(reply).toBeVisible();
	expect(client.POST).toHaveBeenCalledWith(
		help,
		expect.objectContaining({
			params: { path: { tenantId } },
			body: expect.objectContaining({
				expectedMembershipId,
				locale: 'cs',
				routeLabel: m.workspace_singular()
			})
		})
	);
	await expect
		.poll(() => {
			const bounds = reply.element().getBoundingClientRect();
			const panel = screen.getByRole('dialog').element().getBoundingClientRect();
			return bounds.top >= panel.top && bounds.bottom <= panel.bottom;
		})
		.toBe(true);
	expect(screen.getByRole('dialog').element().getBoundingClientRect().top).toBeGreaterThanOrEqual(
		44
	);
	await capture('assistant-landscape');
	await input.click();
	await expect.element(input).toHaveFocus();
});

const haiku = 'claude-haiku-4-5-20251001';
const personal: AssistantStatus = {
	...status,
	workspaceModels: {},
	models: {},
	provider: 'Anthropic',
	model: 'claude-opus-4-6',
	personalModels: { Anthropic: ['claude-opus-4-6', haiku, 'claude-sonnet-4-6'] }
};

it.each([
	[320, 660, 'cs', true, false],
	[375, 740, 'en', false, true],
	[568, 320, 'cs', true, false],
	[768, 900, 'en', true, false],
	[1024, 768, 'cs', false, true],
	[1440, 900, 'en', false, true],
	[1440, 900, 'cs', false, false],
	[2560, 1200, 'cs', true, true]
] as const)(
	'uses the footer picker with a keyboard at %ix%i %s dark=%s expanded=%s',
	async (width, height, locale, dark, expanded) => {
		await page.viewport(width, height);
		overwriteGetLocale(() => locale);
		document.documentElement.classList.toggle('dark', dark);
		if (expanded) {
			route.route = { id: '/(app)/t/[tenantId]/assistant' };
			route.url = new URL('http://localhost/t/' + tenantId + '/assistant');
		}
		fixture(true, user, personal);
		const screen = await renderWorkspace(user, personal);
		if (!expanded) await screen.getByRole('button', { name: m.assistant_help_open() }).click();
		const picker = screen.getByRole('combobox', { name: m.admin_assistant_modelLabel() });
		await expect.poll(() => picker.element().textContent).toContain('Claude Haiku 4.5');
		await expect.poll(() => picker.element().textContent).toContain(m.assistant_chat_personal());
		await expect.element(picker).toBeEnabled();
		expect(picker.element().closest('form')).not.toBeNull();
		expect(picker.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
		if (width >= 1440 && expanded)
			await expect
				.element(screen.getByText('Protecting my account', { exact: true }))
				.toBeVisible();
		await capture('composer-' + width + '-' + locale);
		(picker.element() as HTMLElement).focus();
		await userEvent.keyboard('{Enter}');
		const listbox = screen.getByRole('listbox');
		await expect.element(listbox).toBeVisible();
		await expect.poll(() => listbox.element().textContent).toContain('Claude Sonnet 4.6');
		await expect.poll(() => listbox.element().textContent).toContain(m.assistant_model_expensive());
		await capture('picker-' + width + '-' + locale);
		const bounds = listbox.element().getBoundingClientRect();
		const panel = screen.getByRole('dialog').element().getBoundingClientRect();
		expect(bounds.top).toBeGreaterThanOrEqual(panel.top - 1);
		expect(bounds.left).toBeGreaterThanOrEqual(panel.left - 1);
		expect(bounds.right).toBeLessThanOrEqual(panel.right + 1);
		expect(bounds.bottom).toBeLessThanOrEqual(panel.bottom + 1);
		await userEvent.keyboard('{Escape}');
		await expect.element(picker).toHaveFocus();
		await userEvent.keyboard('{Enter}{ArrowDown}{Enter}');
		await expect.poll(() => picker.element().textContent).toContain('Claude Sonnet 4.6');
		await expect.poll(() => picker.element().textContent).toContain(m.assistant_model_expensive());
		expect(client.POST).not.toHaveBeenCalled();
	}
);

it('preserves a temporary draft and messages across saved chats without persisting them', async () => {
	const { screen, chats, button, ask } = await show();
	await ask('Only in memory');
	await expect.element(screen.getByText(answer)).toBeVisible();
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	await input.fill('My draft');
	await chats.click();
	await userEvent.keyboard('{Escape}');
	await expect.element(input).toHaveValue('My draft');
	await chats.click();
	await button(m.assistant_chat_new()).click();
	await expect.element(input).toHaveValue('');
	await expect.element(screen.getByText('Only in memory')).not.toBeInTheDocument();
	expect(client.POST.mock.calls[1]?.[1]).not.toHaveProperty('body');
	await input.fill('A different draft');
	await chats.click();
	await button(m.assistant_chat_resume()).click();
	await expect.element(input).toHaveValue('My draft');
	await expect.element(screen.getByText('Only in memory')).toBeVisible();
	expect(client.POST).toHaveBeenCalledTimes(2);
});

it('explains unavailable history without requesting any saved chats', async () => {
	const catalog = { ...status, historyEnabled: false };
	await page.viewport(1440, 900);
	route.route = { id: '/(app)/t/[tenantId]/assistant' };
	route.url = new URL('http://localhost/t/' + tenantId + '/assistant');
	fixture(true, user, catalog);
	const screen = await renderWorkspace(user, catalog);
	await screen.getByRole('button', { name: m.assistant_chat_history() }).click();
	await expect.element(screen.getByText(m.assistant_chat_unavailable())).toBeVisible();
	await capture('history-unavailable');
	expect(client.GET.mock.calls.some(([path]) => path === list)).toBe(false);
	expect(client.POST).not.toHaveBeenCalled();
});

it('waits for keys, distinguishes failed reads from missing credentials and retries without charging', async () => {
	await page.viewport(375, 720);
	fixture(true, user, personal);
	const screen = await renderWorkspace(user, personal);
	const original = client.GET.getMockImplementation()!;
	const deferred = Promise.withResolvers<{ response: Response }>();
	let reads = 0;
	client.GET.mockImplementation(async (path: string, options: unknown) => {
		if (path !== base + 'personal-keys') return original(path, options);
		if (++reads === 1) return deferred.promise;
		return original(path, options);
	});
	await screen.getByRole('button', { name: m.assistant_help_open() }).click();
	await expect.element(screen.getByText(m.assistant_model_loading())).toBeVisible();
	await expect.element(screen.getByText(m.assistant_model_missing())).not.toBeInTheDocument();
	deferred.resolve({ response: new Response(null, { status: 503 }) });
	await expect.element(screen.getByText(m.assistant_keys_loadError())).toBeVisible();
	await expect.element(screen.getByText(m.assistant_model_missing())).not.toBeInTheDocument();
	await screen.getByRole('button', { name: m.assistant_help_retry() }).click();
	await expect.element(screen.getByText('Claude Haiku 4.5')).toBeVisible();
	await expect.element(screen.getByText(m.assistant_keys_loadError())).not.toBeInTheDocument();
	expect(client.POST).not.toHaveBeenCalled();
});

it('keeps the selected personal revision unavailable after rotation instead of rebinding on reopen', async () => {
	const { screen, button, model } = await show();
	await model.click();
	await screen.getByRole('option', { name: /My key/ }).click();
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	await input.fill('My question');
	await userEvent.keyboard('{Enter}');
	await expect.element(button(m.assistant_model_cancel())).toHaveFocus();
	await userEvent.keyboard('{Escape}');
	await expect.element(input).toHaveFocus();
	await button(m.assistant_help_close()).click();
	const original = client.GET.getMockImplementation()!;
	client.GET.mockImplementation(async (path: string, options: unknown) =>
		path === base + 'personal-keys'
			? {
					response: new Response(),
					data: { allowed: true, keys: [{ provider: 'Gateway', revision: id, usable: true }] }
				}
			: original(path, options)
	);
	await button(m.assistant_help_open()).click();
	await expect.element(screen.getByText(m.assistant_model_lost())).toBeVisible();
	await expect.element(input).toHaveValue('My question');
	await userEvent.keyboard('{Enter}');
	await expect.element(screen.getByRole('alert')).toHaveTextContent(m.assistant_chat_no_model());
	expect(client.POST).not.toHaveBeenCalled();
});

it('shows request limits separately and keeps local commands free at the limit', async () => {
	const catalog = { ...personal, usedToday: 20 };
	await page.viewport(375, 720);
	fixture(true, user, catalog);
	const screen = await renderWorkspace(user, catalog);
	await screen.getByRole('button', { name: m.assistant_help_open() }).click();
	await screen.getByRole('button', { name: m.assistant_help_external() }).click();
	await expect
		.element(screen.getByText(m.assistant_chat_usage({ used: 20, limit: 20 })))
		.toBeVisible();
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	await input.fill('Question');
	await userEvent.keyboard('{Enter}');
	await expect.element(screen.getByRole('alert')).toHaveTextContent(m.assistant_chat_limited());
	await input.fill('Open Settings');
	await userEvent.keyboard('{Enter}');
	await vi.waitFor(() => expect(goto).toHaveBeenCalledWith('/settings'));
	expect(client.POST).not.toHaveBeenCalled();
});

it('confirms workspace billing once and sends the exact workspace connection on every turn', async () => {
	const catalog = {
		...status,
		models: {},
		premiumModels: { Gateway: ['Premium alias'] },
		workspaceModels: { Gateway: ['Premium alias', 'Atlas'] }
	};
	const { screen, button, ask, model } = await show(true, 320, user, catalog);
	await expect.poll(() => model.element().textContent).toContain('Atlas');
	await expect.poll(() => model.element().textContent).toContain('Workspace key');
	await ask('Synthetic question');
	await expect.element(button(m.assistant_model_cancel())).toHaveFocus();
	await capture('workspace-confirm-320');
	expect(client.POST).not.toHaveBeenCalled();
	await button(m.assistant_model_workspaceCharge()).click();
	await expect.element(screen.getByText(answer)).toBeVisible();
	await ask('Another question');
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledTimes(2));
	for (const [, init] of client.POST.mock.calls) {
		expect(init.body).toMatchObject({
			fundingSource: 'Workspace',
			credentialRevision: catalog.workspaceKeyRevisions!.Gateway,
			model: 'Atlas',
			provider: 'Gateway'
		});
		expect(init.body).not.toHaveProperty('personalKeyRevision');
	}
});

it('does not default to a premium or restricted alias and keeps long labels inside the phone', async () => {
	const provider = 'SyntheticProvider'.repeat(4);
	const modelName = 'SyntheticModel'.repeat(6);
	const catalog = {
		...status,
		models: { [provider]: [modelName, 'Restricted'] },
		platformKeyRevisions: { [provider]: revision },
		personalModels: {},
		workspaceModels: {},
		premiumModels: { [provider]: [modelName] },
		restrictedModels: { [provider]: ['Restricted'] }
	};
	const { screen, model, ask } = await show(true, 320, user, catalog);
	await expect.poll(() => model.element().textContent).toContain(m.assistant_model_choose());
	await ask('No model yet');
	expect(client.POST).not.toHaveBeenCalled();
	await model.click();
	await screen.getByRole('option', { name: /SyntheticModel/ }).click();
	await expect.poll(() => model.element().textContent).toContain(m.assistant_model_expensive());
	const form = model.element().closest('form')!;
	expect(form.scrollWidth).toBe(form.clientWidth);
	await ask('Read the long answer');
	await expect.element(screen.getByText(answer)).toBeVisible();
	expect(client.POST.mock.calls[0]![1].body).toMatchObject({
		provider,
		model: modelName,
		fundingSource: 'Platform'
	});
});

it('never renders a late history result when access was revoked during the request', async () => {
	const { chats, screen, button } = await show();
	const original = client.GET.getMockImplementation()!;
	const delay = Promise.withResolvers<void>();
	let revoked = false;
	client.GET.mockImplementation(async (path: string, options: unknown) => {
		if (path === list) await delay.promise;
		if (path === base + 'status' && revoked)
			return { data: { ...status, historyEnabled: false }, response: new Response() };
		return original(path, options);
	});
	await chats.click();
	await vi.waitFor(() => expect(client.GET.mock.calls.some(([path]) => path === list)).toBe(true));
	revoked = true;
	delay.resolve();
	await vi.waitFor(() => expect(document.querySelector('dialog')).toBeNull());
	expect(document.body.textContent).not.toContain('Protecting my account');
	expect(refreshAll).toHaveBeenCalledOnce();
	await screen.rerender({ assistantStatus: { ...status, historyEnabled: false } });
	await button(m.assistant_help_open()).click();
	await expect.element(screen.getByLabelText(m.assistant_help_questionLabel())).toHaveValue('');
	await chats.click();
	await expect.element(screen.getByText(m.assistant_chat_unavailable())).toBeVisible();
	expect(client.GET.mock.calls.filter(([path]) => path === list)).toHaveLength(1);
	expect(client.POST).not.toHaveBeenCalled();
});

it('keeps long replies scrollable without moving the composer or page', async () => {
	const { screen, ask } = await show(true, 375);
	const text = 'A long synthetic answer. '.repeat(240);
	client.POST.mockImplementationOnce(async () => {
		const response = new Response(
			JSON.stringify({ delta: text }) + '\n' + JSON.stringify({ model: 'Atlas' }) + '\n'
		);
		return { data: response.body, response };
	});
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	const top = input.element().getBoundingClientRect().top;
	await ask('Synthetic question');
	await expect.element(screen.getByText(/A long synthetic answer/)).toBeVisible();
	const transcript = document.getElementById('assistant-help-hint')!.parentElement!;
	expect(transcript.scrollHeight).toBeGreaterThan(transcript.clientHeight * 2);
	transcript.scrollTop = transcript.scrollHeight;
	await vi.waitFor(() => expect(transcript.scrollTop).toBeGreaterThan(0));
	expect(input.element().getBoundingClientRect().top).toBe(top);
	expect(window.scrollY).toBe(0);
});

it.each(['missing', 'denied', 'empty'])(
	'distinguishes %s model availability without a payment prompt',
	async (reason) => {
		const catalog = reason === 'empty' ? { ...personal, personalModels: {} } : personal;
		await page.viewport(375, 720);
		fixture(false, user, catalog);
		const screen = await renderWorkspace(user, catalog);
		if (reason === 'denied') {
			const original = client.GET.getMockImplementation()!;
			client.GET.mockImplementation(async (path: string, options: unknown) =>
				path === base + 'personal-keys'
					? { data: { allowed: false, keys: [] }, response: new Response() }
					: original(path, options)
			);
		}
		await screen.getByRole('button', { name: m.assistant_help_open() }).click();
		const message =
			reason === 'empty'
				? m.assistant_model_empty()
				: reason === 'missing'
					? m.assistant_model_missing()
					: m.assistant_model_denied();
		await expect.element(screen.getByRole('dialog').getByText(message)).toBeVisible();
		await expect.element(screen.getByRole('combobox', { name: 'Model' })).toBeDisabled();
		expect(client.POST).not.toHaveBeenCalled();
	}
);

it('requires a new confirmation after a second personal rotation before the first paid send', async () => {
	const { screen, button, ask, chats } = await show();
	const original = client.GET.getMockImplementation()!;
	const pinned = '00000000-0000-0000-0000-000000000008';
	let activeRevision = revision;
	client.GET.mockImplementation(async (path: string, options: unknown) => {
		const result = await original(path, options);
		if (path === detail)
			return {
				...result,
				data: { ...result.data, credentialRevision: pinned, fundingSource: 'Personal' }
			};
		if (path === base + 'personal-keys')
			return {
				...result,
				data: {
					allowed: true,
					keys: [{ provider: 'Gateway', revision: activeRevision, usable: true }]
				}
			};
		return result;
	});
	await chats.click();
	await screen.getByText('Protecting my account', { exact: true }).click();
	await button(m.assistant_chat_accept()).click();
	await ask('Check access');
	activeRevision = id;
	await button(m.assistant_model_charge()).click();
	await expect.element(button(m.assistant_chat_accept())).toBeVisible();
	expect(client.POST).not.toHaveBeenCalled();
	await button(m.assistant_chat_accept()).click();
	await ask('Check access');
	await button(m.assistant_model_charge()).click();
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
	expect(client.POST.mock.calls[0]![1].body).toMatchObject({
		previousCredentialRevision: pinned,
		credentialRevision: id,
		fundingSource: 'Personal'
	});
});

it('refreshes recents without taking focus if controls become disabled during creation', async () => {
	fixture();
	const select = vi.fn();
	const screen = await render(AssistantConversations, { workspace: scope, select });
	const created = Promise.withResolvers<void>();
	client.POST.mockImplementationOnce(async () => {
		await created.promise;
		return { data: emptyChat, response: new Response() };
	});
	await screen.getByRole('button', { name: m.assistant_chat_new() }).click();
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
	await screen.rerender({ disabled: true });
	client.GET.mockResolvedValueOnce({
		data: { retentionDays: 30, conversations: [{ ...emptyChat, title: 'Just created' }] },
		response: new Response()
	});
	created.resolve();
	await expect.element(screen.getByText('Just created')).toBeVisible();
	expect(select).not.toHaveBeenCalled();
	expect(client.POST).toHaveBeenCalledOnce();
});

it('rechecks workspace consent on a live rotation and ignores an older focus check', async () => {
	const { screen, chats, button, ask } = await show();
	await chats.click();
	await screen.getByText('Recent sign-ins', { exact: true }).click();
	const accept = button(m.assistant_chat_accept());
	await accept.click();
	await ask('Do not lose this');
	const charge = button(m.assistant_model_workspaceCharge());
	await expect.element(charge).toBeVisible();
	const original = client.GET.getMockImplementation()!;
	const delay = Promise.withResolvers<void>();
	let first = true;
	client.GET.mockImplementation(async (path: string, options: unknown) => {
		if (path !== base + 'status') return original(path, options);
		if (first) {
			first = false;
			await delay.promise;
			return original(path, options);
		}
		return {
			data: { ...status, workspaceKeyRevisions: { Gateway: revision } },
			response: new Response()
		};
	});
	try {
		window.dispatchEvent(new Event('focus'));
		await vi.waitFor(() => expect(first).toBe(false));
		await charge.click();
		await expect.element(accept).toBeVisible();
	} finally {
		delay.resolve();
	}
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	await expect.element(input).toHaveValue('Do not lose this');
	await expect.element(screen.getByText(answer)).toBeVisible();
	await accept.click();
	await userEvent.keyboard('{Enter}');
	await expect.element(charge).toBeVisible();
	expect(client.POST).not.toHaveBeenCalled();
	await charge.click();
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
	expect(client.POST.mock.calls[0]![1].body).toMatchObject({
		question: 'Do not lose this',
		fundingSource: 'Workspace',
		provider: 'Gateway',
		model: 'Atlas',
		credentialRevision: revision,
		previousCredentialRevision: chat('', 1).credentialRevision
	});
});

it('keeps the draft and requires a deliberate platform selection when the key rotates before send', async () => {
	const { screen, model, ask } = await show();
	await expect.poll(() => model.element().textContent).toContain('Platform key');
	const original = client.GET.getMockImplementation()!;
	client.GET.mockImplementation(async (path: string, options: unknown) =>
		path === base + 'status'
			? {
					data: {
						...status,
						platformKeyRevisions: { ...status.platformKeyRevisions, Anthropic: revision }
					},
					response: new Response()
				}
			: original(path, options)
	);
	await ask('Keep my choice');
	await expect.element(screen.getByText(m.assistant_model_lost())).toBeVisible();
	await expect
		.element(screen.getByLabelText(m.assistant_help_questionLabel()))
		.toHaveValue('Keep my choice');
	expect(client.POST).not.toHaveBeenCalled();
	await model.click();
	await screen.getByRole('option', { name: /Sonnet/ }).click();
	await ask('Keep my choice');
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
	expect(client.POST.mock.calls[0]![1].body).toMatchObject({
		fundingSource: 'Platform',
		provider: 'Anthropic',
		credentialRevision: revision
	});
});

it.each(['before delivery', 'during streaming', 'with a revoked membership'])(
	'rechecks access when a saved chat disappears %s',
	async (reason) => {
		const { screen, chats, button, ask } = await show();
		const input = screen.getByLabelText(m.assistant_help_questionLabel());
		await input.fill('My temporary draft');
		await chats.click();
		await screen.getByText('Recent sign-ins', { exact: true }).click();
		await button(m.assistant_chat_accept()).click();
		const original = client.GET.getMockImplementation()!;
		client.POST.mockImplementationOnce(async () => {
			client.GET.mockImplementation(async (path: string, options: unknown) => {
				if (path === base + 'status' && reason === 'with a revoked membership')
					return { data: { ...status, membershipId: id }, response: new Response() };
				if (path === detail) return { response: new Response(null, { status: 404 }) };
				return original(path, options);
			});
			if (reason !== 'during streaming') return { response: new Response(null, { status: 404 }) };
			const response = new Response(
				'{"delta":"Provisional"}\n{"code":"assistant_not_available"}\n'
			);
			return { response, data: response.body };
		});
		await ask('Never replay this');
		await button(m.assistant_model_workspaceCharge()).click();
		if (reason === 'with a revoked membership') {
			await vi.waitFor(() => expect(document.querySelector('dialog')).toBeNull());
			expect(document.body.textContent).not.toContain(answer);
			expect(refreshAll).not.toHaveBeenCalled();
		} else {
			const reload = button(m.assistant_chat_reload());
			await expect.element(reload).toBeVisible();
			await expect.element(input).toHaveValue('Never replay this');
			await expect.element(button(m.assistant_help_retry())).not.toBeInTheDocument();
			await reload.click();
			await expect.element(input).toHaveValue('My temporary draft');
			await expect.element(screen.getByText(m.assistant_chat_missing())).toBeVisible();
			await expect.element(screen.getByText(answer)).not.toBeInTheDocument();
		}
		expect(client.POST).toHaveBeenCalledOnce();
	}
);

it('asks for consent again before retrying an uncertain personal charge in temporary chat', async () => {
	const { button, ask } = await show(true, 320, user, personal);
	client.POST.mockRejectedValueOnce(new Error('Lost completion'));
	await ask('Check access');
	const confirm = button(m.assistant_model_charge());
	await confirm.click();
	await button(m.assistant_help_retry()).click();
	await expect.element(confirm).toBeVisible();
	expect(client.POST).toHaveBeenCalledOnce();
	await confirm.click();
	await vi.waitFor(() => expect(client.POST).toHaveBeenCalledTimes(2));
	expect(client.POST.mock.calls[1]![1].body).toEqual(client.POST.mock.calls[0]![1].body);
});

it('treats a 404 outside saved history as a denial', async () => {
	const { ask } = await show();
	client.POST.mockResolvedValueOnce({ response: new Response(null, { status: 404 }) });
	await ask('Check access');
	await vi.waitFor(() => expect(document.querySelector('dialog')).toBeNull());
	expect(refreshAll).not.toHaveBeenCalled();
	expect(client.POST).toHaveBeenCalledOnce();
});

it('requires a history read after a gateway timeout even with an unchanged key', async () => {
	const { screen, chats, button, ask } = await show();
	await chats.click();
	await screen.getByText('Protecting my account', { exact: true }).click();
	client.POST.mockResolvedValueOnce({ response: new Response(null, { status: 504 }) });
	await ask('Paid question');
	await button(m.assistant_model_charge()).click();
	await expect.element(button(m.assistant_chat_reload())).toBeVisible();
	await expect.element(button(m.assistant_help_retry())).not.toBeInTheDocument();
	expect(client.POST.mock.calls[0]![1].body).not.toHaveProperty('previousCredentialRevision');
	expect(client.POST).toHaveBeenCalledOnce();
});

it.each(['lost completion', 'history conflict', 'cancelled delivery'])(
	'reloads a saved chat after %s without repeating a paid submission',
	async (reason) => {
		const { screen, chats, button, ask } = await show();
		const original = client.GET.getMockImplementation()!;
		await chats.click();
		await screen.getByText('Recent sign-ins', { exact: true }).click();
		await button(m.assistant_chat_accept()).click();
		client.POST.mockImplementationOnce(async () => {
			if (reason === 'cancelled delivery')
				return { data: new ReadableStream(), response: new Response() };
			if (reason === 'history conflict')
				return {
					response: new Response(null, { status: 409 }),
					error: { code: 'assistant_history_conflict' }
				};
			const response = new Response('{"delta":"Provisional"}\n');
			return { response, data: response.body };
		});
		await ask('Paid question');
		await button(m.assistant_model_workspaceCharge()).click();
		if (reason === 'cancelled delivery') {
			await vi.waitFor(() => expect(client.POST).toHaveBeenCalledOnce());
			await button(m.assistant_help_cancel()).click();
		}
		const reload = button(m.assistant_chat_reload());
		await expect.element(reload).toBeVisible();
		await expect.element(button(m.assistant_help_retry())).not.toBeInTheDocument();
		client.GET.mockImplementation(async (path: string, options: unknown) => {
			const result = await original(path, options);
			if (path !== detail) return result;
			const data = result.data;
			return {
				...result,
				data: {
					...data,
					credentialRevision: status.workspaceKeyRevisions!.Gateway,
					turnCount: 2,
					turns: [
						...data.turns,
						{ ...data.turns[0], question: 'Paid question', answer: 'Already committed' }
					]
				}
			};
		});
		await reload.click();
		await expect.element(screen.getByText('Already committed')).toBeVisible();
		await expect.element(screen.getByLabelText(m.assistant_help_questionLabel())).toHaveValue('');
		await expect.element(button(m.assistant_chat_accept())).not.toBeInTheDocument();
		expect(client.POST).toHaveBeenCalledOnce();
	}
);

it('allows a verified platform selection while refreshing unrelated personal keys', async () => {
	const { button, model, ask, screen } = await show();
	await expect.poll(() => model.element().textContent).toContain('Platform key');
	await button(m.assistant_help_close()).click();
	const original = client.GET.getMockImplementation()!;
	const delay = Promise.withResolvers<void>();
	client.GET.mockImplementation(async (path: string, options: unknown) => {
		if (path === base + 'personal-keys') await delay.promise;
		return original(path, options);
	});
	try {
		await button(m.assistant_help_open()).click();
		await ask('Quick follow-up');
		await expect.element(screen.getByText(answer)).toBeVisible();
		expect(client.POST).toHaveBeenCalledOnce();
		expect(client.POST.mock.calls[0]![1].body).toMatchObject({
			fundingSource: 'Platform',
			credentialRevision: status.platformKeyRevisions!.Anthropic
		});
	} finally {
		delay.resolve();
	}
});

it('returns to the temporary draft when a saved conversation expires during recovery', async () => {
	const { screen, chats, button, ask } = await show();
	const input = screen.getByLabelText(m.assistant_help_questionLabel());
	await input.fill('Keep this draft');
	await chats.click();
	await screen.getByText('Recent sign-ins', { exact: true }).click();
	await button(m.assistant_chat_accept()).click();
	client.POST.mockRejectedValueOnce(new Error('Lost delivery'));
	await ask('Check access');
	await button(m.assistant_model_workspaceCharge()).click();
	const original = client.GET.getMockImplementation()!;
	client.GET.mockImplementation(async (path: string, options: unknown) =>
		path === detail ? { response: new Response(null, { status: 404 }) } : original(path, options)
	);
	await button(m.assistant_chat_reload()).click();
	await expect.element(input).toHaveValue('Keep this draft');
	await expect.element(screen.getByText(m.assistant_chat_missing())).toBeVisible();
	expect(client.POST).toHaveBeenCalledOnce();
});
