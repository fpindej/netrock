import axe from 'axe-core';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { page as route } from '$app/state';
import { goto } from '$app/navigation';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import type { AssistantConversation, AssistantStatus, User } from '#lib/types';
import { workspace as scope } from '../../lib/components/assistant/test-fixtures/workspace';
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

function fixture(keys = true, account = user) {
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
					return ok(status);
				case base + 'personal-keys':
					return ok({
						allowed: true,
						keys: keys ? [{ provider: 'Gateway', revision, usable: true }] : []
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

function renderWorkspace(account = user) {
	return render(Workspace, {
		user: account,
		workspace,
		destinations: [workspace],
		assistantAvailable: true,
		assistantStatus: status
	});
}

async function show(keys = true, width = 1440, account = user) {
	await page.viewport(width, width === 1440 ? 900 : 740);
	fixture(keys, account);
	const screen = await renderWorkspace(account);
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
	if (innerWidth === 375) {
		const { violations } = await axe.run(dialog);
		expect(violations.map((v) => [v.id, v.nodes.map((n) => n.target)])).toEqual([]);
	}
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
		await document.fonts.ready;
		await Promise.allSettled(
			document
				.getAnimations()
				.filter((a) => a.effect?.getComputedTiming().endTime !== Infinity)
				.map((a) => a.finished)
		);
		await page.screenshot({ path: '../../../test-results/workspace/' + name + '.png' });
	}
}

it('creates a saved chat, selects a personal source and pins it after the first reply', async () => {
	const { screen, chats, button, model, ask } = await show();
	await chats.click();
	await button('New saved chat').click();
	const composer = screen.getByLabelText(m.assistant_help_questionLabel());
	await expect.element(composer).toHaveFocus();
	await expect.element(screen.getByRole('heading', { name: 'Saved chat' })).toBeVisible();
	await model.selectOptions(screen.getByRole('option', { name: /My key/ }));
	await ask('Where do I set up 2FA?');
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
	await model.selectOptions(
		screen.getByRole('option', { name: 'Platform key · Gateway / Atlas', exact: true })
	);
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

it('requires a payer and submits the exact selected workspace key', async () => {
	const { screen, model, ask } = await show();
	await ask('Who pays?');
	await expect.element(screen.getByRole('alert')).toHaveTextContent(m.assistant_chat_no_model());
	expect(client.POST).not.toHaveBeenCalled();
	await model.selectOptions(
		screen.getByRole('option', { name: 'Workspace key · Gateway / Atlas' })
	);
	await ask('How can I sign in?');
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
	await screen
		.getByLabelText(m.admin_assistant_modelLabel(), { exact: true })
		.selectOptions(
			screen.getByRole('option', { name: m.assistant_chat_workspace() + ' · Gateway / Atlas' })
		);
	await input.fill('Question');
	await userEvent.keyboard('{Enter}');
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
