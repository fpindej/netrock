import axe from 'axe-core';
import { afterEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import type { components } from '#lib/api/v1';
import { toast } from '#lib/components/ui/sonner';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import { workspace } from './test-fixtures/workspace';
import AssistantPersonalKeys from './AssistantPersonalKeys.svelte';
import '../../../styles/index.css';

const originalLocale = getLocale;
const revision = '00000000-0000-0000-0000-000000000001';
const stored = { provider: 'Gateway', revision, usable: true };
const endpoint = '/api/v1/t/{tenantId}/assistant/personal-keys';
const params = { path: { tenantId: workspace.tenantId } };

function mockList(keys: (typeof stored)[] = [], allowed = true) {
	return vi.spyOn(browserClient, 'GET').mockResolvedValue({
		response: new Response(),
		data: { keys, allowed } satisfies components['schemas']['AssistantPersonalKeysResponse']
	} as unknown as Awaited<ReturnType<typeof browserClient.GET>>);
}

afterEach(() => {
	overwriteGetLocale(originalLocale);
	document.documentElement.classList.remove('dark');
	delete document.documentElement.dataset.palette;
	document.body.style.padding = '';
});

it.each([false, true])(
	'saves only an explicit submission and clears the key (rotation %s)',
	async (rotate) => {
		const get = mockList(rotate ? [stored] : []);
		const put = vi.spyOn(browserClient, 'PUT').mockResolvedValue({
			response: new Response(null, { status: 204 })
		} as Awaited<ReturnType<typeof browserClient.PUT>>);
		vi.spyOn(toast, 'success').mockReturnValue('ok');
		const screen = await render(AssistantPersonalKeys, {
			workspace,
			providers: { Gateway: ['Atlas'] }
		});
		const open = screen.getByRole('button', { name: rotate ? 'Replace key' : 'Add key' });
		await open.click();
		expect(get).toHaveBeenCalledWith(
			endpoint,
			expect.objectContaining({ params, cache: 'no-store' })
		);
		const input = screen.getByLabelText('New API key for Gateway');
		await expect.element(input).toHaveFocus();
		await expect.element(input).toHaveAttribute('type', 'password');
		await input.fill('   ');
		await expect.element(screen.getByRole('button', { name: 'Save key' })).toBeDisabled();
		await input.fill(' test-only ');
		expect(put).not.toHaveBeenCalled();
		await userEvent.keyboard('{Enter}');
		expect(put).toHaveBeenCalledWith(
			endpoint,
			expect.objectContaining({
				params,
				body: {
					expectedMembershipId: workspace.expectedMembershipId,
					provider: 'Gateway',
					apiKey: 'test-only',
					revision: rotate ? revision : '00000000-0000-0000-0000-000000000000'
				}
			})
		);
		await open.click();
		await expect.element(input).toHaveValue('');
	}
);

it('does not carry a draft into another provider or retain it across policy changes', async () => {
	mockList([stored]);
	const screen = await render(AssistantPersonalKeys, {
		workspace,
		providers: { Gateway: ['Atlas'], Second: ['B'] }
	});
	await screen.getByRole('button', { name: 'Replace key' }).click();
	const key = screen.getByLabelText('New API key for Gateway');
	await key.fill('test-only');
	await screen.getByRole('button', { name: 'Add key' }).click();
	await expect.element(screen.getByLabelText('New API key for Second')).toHaveValue('');
	await screen.getByRole('button', { name: 'Replace key' }).click();
	await key.fill('test-only');
	await screen.rerender({ providers: {} });
	await expect.element(key).not.toBeInTheDocument();
	await screen.rerender({ providers: { Gateway: ['Atlas'] } });
	await screen.getByRole('button', { name: 'Replace key' }).click();
	await expect.element(key).toHaveValue('');
});

it('allows only confirmed removal outside a workspace, even with a stale positive inventory', async () => {
	const get = mockList([stored]);
	const remove = vi.spyOn(browserClient, 'DELETE').mockResolvedValue({
		response: new Response(null, { status: 204 })
	} as Awaited<ReturnType<typeof browserClient.DELETE>>);
	vi.spyOn(toast, 'success').mockReturnValue('ok');
	const screen = await render(AssistantPersonalKeys, {
		providers: { Gateway: ['Atlas'], Second: ['B'] }
	});
	await expect.element(screen.getByText('Gateway')).toBeVisible();
	expect(get).toHaveBeenCalledWith(
		'/api/v1/assistant/personal-keys',
		expect.objectContaining({ cache: 'no-store' })
	);
	await expect.element(screen.getByRole('button', { name: 'Add key' })).not.toBeInTheDocument();
	await expect
		.element(screen.getByRole('button', { name: m.admin_assistant_test() }))
		.not.toBeInTheDocument();
	await expect.element(screen.getByRole('button', { name: 'Replace key' })).not.toBeInTheDocument();
	const action = screen.getByRole('button', { name: 'Remove key' });
	await action.click();
	await expect.element(screen.getByRole('button', { name: 'Cancel' })).toHaveFocus();
	await screen.getByRole('button', { name: 'Cancel' }).click();
	expect(remove).not.toHaveBeenCalled();
	await action.click();
	await action.click();
	expect(remove).toHaveBeenCalledWith(
		'/api/v1/assistant/personal-keys/{revision}',
		expect.objectContaining({ params: { path: { revision } } })
	);
});

it('recovers from a loading error and does not display raw server errors', async () => {
	mockList().mockRejectedValueOnce(new Error('secret'));
	const error = vi.spyOn(toast, 'error').mockReturnValue('error');
	vi.spyOn(browserClient, 'PUT').mockResolvedValue({
		response: new Response(null, { status: 400 }),
		error: { detail: 'secret' }
	} as Awaited<ReturnType<typeof browserClient.PUT>>);
	const screen = await render(AssistantPersonalKeys, {
		workspace,
		providers: { Gateway: ['Atlas'] }
	});
	await screen.getByRole('button', { name: 'Try again' }).click();
	await screen.getByRole('button', { name: 'Add key' }).click();
	await screen.getByLabelText('New API key for Gateway').fill('secret');
	await userEvent.keyboard('{Enter}');
	expect(error).toHaveBeenCalledWith(m.assistant_keys_failure());
	await expect.element(screen.getByText('secret')).not.toBeInTheDocument();
});

it('wraps long provider labels and keeps touch targets readable on a small Czech screen', async () => {
	await page.viewport(320, 680);
	overwriteGetLocale(() => 'cs');
	document.documentElement.classList.add('dark');
	document.documentElement.dataset.palette = 'lagoon';
	document.body.style.padding = '16px';
	const provider = 'a'.repeat(128);
	mockList([{ ...stored, provider }]);
	const screen = await render(AssistantPersonalKeys, {
		workspace,
		providers: { [provider]: ['Atlas'] }
	});
	const button = screen.getByRole('button', { name: m.assistant_keys_replace() });
	await expect.element(button).toBeVisible();
	expect(button.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44);
	expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(320);
	await button.click();
	await expect.element(screen.getByLabelText(m.admin_assistant_key({ provider }))).toBeVisible();
	expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(320);
});

it.each([
	{ width: 375, locale: 'cs', dark: true },
	{ width: 700, locale: 'en', dark: false }
] as const)(
	'shows independent connection actions at $width px in $locale',
	async ({ width, locale, dark }) => {
		await page.viewport(width, dark ? 650 : 460);
		overwriteGetLocale(() => locale);
		document.documentElement.classList.toggle('dark', dark);
		document.documentElement.dataset.palette = dark ? 'iris' : 'pine';
		document.body.style.padding = '16px';
		mockList([
			stored,
			{
				...stored,
				provider: 'Retired',
				usable: false,
				revision: '00000000-0000-0000-0000-000000000002'
			}
		]);
		const screen = await render(AssistantPersonalKeys, {
			workspace,
			providers: { Gateway: ['Atlas'], OpenAI: ['B'] }
		});
		await expect.element(screen.getByText('Gateway')).toBeVisible();
		await expect
			.element(screen.getByRole('button', { name: m.assistant_keys_add() }))
			.toBeVisible();
		await expect
			.element(screen.getByRole('button', { name: m.assistant_keys_replace() }))
			.toBeVisible();
		expect(screen.getByRole('button', { name: m.assistant_keys_remove() }).elements()).toHaveLength(
			2
		);
		await document.fonts.ready;
		const { violations } = await axe.run(document.body);
		expect(
			violations
				.filter((v) => v.impact === 'critical' || v.impact === 'serious')
				.map((v) => [v.id, v.nodes.map((n) => [n.target, n.failureSummary])])
		).toEqual([]);
		if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1') {
			await page.screenshot({
				path: '../../../../test-results/workspace/personal-keys-' + locale + '-' + width + '.png'
			});
		}
	}
);

it('tests the named model only after confirmation with the exact personal key revision', async () => {
	mockList([stored]);
	const post = vi
		.spyOn(browserClient, 'POST')
		.mockResolvedValue({ response: new Response() } as Awaited<
			ReturnType<typeof browserClient.POST>
		>);
	vi.spyOn(toast, 'success').mockReturnValue('ok');
	const screen = await render(AssistantPersonalKeys, {
		workspace,
		providers: { Gateway: ['Atlas'] }
	});
	const test = screen.getByRole('button', { name: m.admin_assistant_test() });
	await test.click();
	await expect
		.element(
			screen.getByText(m.assistant_keys_testConfirm({ provider: 'Gateway', model: 'Atlas' }))
		)
		.toBeVisible();
	await screen.getByRole('button', { name: m.common_cancel() }).click();
	expect(post).not.toHaveBeenCalled();
	await test.click();
	await screen.getByRole('button', { name: m.assistant_keys_sendTest() }).click();
	expect(post).toHaveBeenCalledOnce();
	expect(post).toHaveBeenCalledWith(
		'/api/v1/t/{tenantId}/assistant/help',
		expect.objectContaining({
			params,
			body: {
				expectedMembershipId: workspace.expectedMembershipId,
				question: 'How do I open Settings?',
				locale: 'en',
				provider: 'Gateway',
				model: 'Atlas',
				personalKeyRevision: revision
			}
		})
	);
});

it('shows loading feedback while the personal key inventory is pending', async () => {
	vi.spyOn(browserClient, 'GET').mockImplementation(() => new Promise(() => {}));
	const screen = await render(AssistantPersonalKeys, {
		workspace,
		providers: { Gateway: ['Atlas'] }
	});
	await expect.element(screen.getByRole('status')).toHaveTextContent(m.assistant_keys_loading());
});
