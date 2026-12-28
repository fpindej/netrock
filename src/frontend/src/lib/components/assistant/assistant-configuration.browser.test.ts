import { refreshAll } from '$app/navigation';
import axe from 'axe-core';
import { afterEach, expect, it, vi } from 'vitest';
import { page, userEvent } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import { AssistantConfiguration } from '#lib/components/assistant';
import type { AssistantSettings } from '#lib/types';
import '../../../styles/index.css';

const originalLocale = getLocale;
const config = {
	provider: 'Gateway',
	personalKeysEnabled: false,
	canEnablePersonalKeys: true,
	keyProviders: ['Gateway', 'Second'],
	providers: { Gateway: ['test-model', 'other-model'], Second: ['second-model'] },
	selectedModel: 'test-model',
	hasKey: true,
	canRestoreEnvironmentKey: false,
	userLimit: 20,
	deploymentLimit: 500,
	usedToday: 4,
	timeoutSeconds: 60,
	revision: '00000000-0000-0000-0000-000000000001'
};

async function show(overrides: Partial<AssistantSettings> = {}) {
	return render(AssistantConfiguration, {
		config,
		settings: {
			isEnabled: true,
			availability: 'Available',
			model: 'test-model',
			configuration: config,
			...overrides
		}
	});
}

afterEach(() => {
	overwriteGetLocale(originalLocale);
	document.documentElement.classList.remove('dark');
	delete document.documentElement.dataset.palette;
	document.body.style.padding = '';
});

it.each([
	{ width: 320, locale: 'cs', dark: true },
	{ width: 1440, locale: 'en', dark: false },
	{ width: 375, locale: 'en', dark: false },
	{ width: 1100, locale: 'cs', dark: true }
] as const)('fits the $locale controls at $width px', async ({ width, locale, dark }) => {
	await page.viewport(width, 900);
	overwriteGetLocale(() => locale);
	document.documentElement.classList.toggle('dark', dark);
	document.documentElement.dataset.palette = 'iris';
	document.body.style.padding = width < 640 ? '16px' : '36px';
	const screen = await show();
	const box = (name: string) =>
		screen.getByRole('heading', { name, exact: true }).element().getBoundingClientRect();
	const key = box(m.admin_assistant_credentials());
	const limits = box(m.admin_assistant_limits());
	expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
	expect(
		screen.getByRole('button', { name: m.admin_assistant_test() }).element().getBoundingClientRect()
			.height
	).toBeGreaterThanOrEqual(44);
	if (width > 900) expect(limits.top).toBeCloseTo(key.top, 0);
	else expect(limits.top).toBeGreaterThan(key.bottom);
});

it('sends a replacement only on submit, clears it and requires confirmation to revoke', async () => {
	const put = vi
		.spyOn(browserClient, 'PUT')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.PUT>
		>);
	vi.spyOn(toast, 'success').mockReturnValue('toast');
	const screen = await show();
	const key = screen.getByLabelText('New API key for Gateway');
	await key.fill('    ');
	await expect.element(screen.getByRole('button', { name: 'Save key' })).toBeDisabled();
	await key.fill('  dummy-secret  ');
	await userEvent.keyboard('{Enter}');
	expect(put).toHaveBeenCalledWith('/api/v1/admin/assistant/configuration', {
		body: { revision: config.revision, apiKey: 'dummy-secret' }
	});
	await expect.element(key).toHaveValue('');
	await screen.getByRole('button', { name: 'Revoke key' }).click();
	expect(put).toHaveBeenCalledTimes(1);
	await screen.getByRole('button', { name: 'Revoke key' }).click();
	expect(put).toHaveBeenCalledWith('/api/v1/admin/assistant/configuration', {
		body: { revision: config.revision, revoke: true }
	});
});

it('keeps configuration reachable while off and prevents a test', async () => {
	const screen = await show({ availability: 'TurnedOff', isEnabled: false });
	await expect
		.element(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.toBeEnabled();
	await expect.element(screen.getByRole('button', { name: 'Test connection' })).toBeDisabled();
	await expect.element(screen.getByLabelText('New API key for Gateway')).toBeEnabled();
});

it('selects only approved provider and model pairs and disables testing until saved', async () => {
	const put = vi
		.spyOn(browserClient, 'PUT')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.PUT>
		>);
	vi.spyOn(toast, 'success').mockReturnValue('toast');
	const screen = await show();
	await screen.getByLabelText('Provider', { exact: true }).click();
	await userEvent.keyboard('{End}{Enter}');
	await expect
		.element(screen.getByLabelText('Model', { exact: true }))
		.toHaveTextContent('second-model');
	await expect.element(screen.getByRole('button', { name: 'Test connection' })).toBeDisabled();
	await screen.getByRole('button', { name: 'Save connection' }).click();
	expect(put).toHaveBeenCalledWith('/api/v1/admin/assistant/configuration', {
		body: { provider: 'Second', model: 'second-model', revision: config.revision }
	});
});

it('shows a stale edit separately and clears the key', async () => {
	vi.spyOn(browserClient, 'PUT').mockResolvedValue({
		response: new Response(null, { status: 409 }),
		error: { status: 409, code: 'assistant_configuration_conflict' }
	} as Awaited<ReturnType<typeof browserClient.PUT>>);
	const error = vi.spyOn(toast, 'error').mockReturnValue('error');
	const screen = await show();
	const key = screen.getByLabelText('New API key for Gateway');
	await key.fill('test-only');
	await screen.getByRole('button', { name: 'Save key' }).click();
	expect(error).toHaveBeenCalledWith(m.error_assistant_configurationConflict());
	await expect.element(key).toHaveValue('');
});

it('restores the environment key only by explicit action', async () => {
	const put = vi
		.spyOn(browserClient, 'PUT')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.PUT>
		>);
	vi.spyOn(toast, 'success').mockReturnValue('toast');
	const available = {
		...config,
		provider: 'Default',
		providers: { Default: ['test-model'] },
		hasKey: false,
		canRestoreEnvironmentKey: true
	};
	const screen = await render(AssistantConfiguration, {
		config: available,
		settings: { isEnabled: false, availability: 'NotConfigured', configuration: available }
	});
	expect(put).not.toHaveBeenCalled();
	await screen.getByRole('button', { name: 'Use environment key' }).click();
	expect(put).toHaveBeenCalledWith('/api/v1/admin/assistant/configuration', {
		body: { revision: config.revision, useEnvironmentKey: true }
	});
});

it('revokes a secondary deployment key without changing the default or sending a draft', async () => {
	const put = vi
		.spyOn(browserClient, 'PUT')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.PUT>
		>);
	vi.spyOn(toast, 'success').mockReturnValue('toast');
	const screen = await show();
	await screen.getByLabelText('New API key for Gateway').fill('unsaved');
	await screen.getByRole('button', { name: 'Revoke key for Second' }).click();
	await expect
		.element(screen.getByText('Remove the key for Second?', { exact: false }))
		.toBeVisible();
	await screen.getByRole('button', { name: 'Revoke key', exact: true }).click();
	expect(put).toHaveBeenLastCalledWith('/api/v1/admin/assistant/configuration', {
		body: { revision: config.revision, provider: 'Second', revoke: true }
	});
	await expect
		.element(screen.getByRole('heading', { name: m.admin_assistant_credentials() }))
		.toHaveFocus();
});

it('wraps a retained provider name and returns focus to its revoke button after cancelling', async () => {
	await page.viewport(320, 680);
	overwriteGetLocale(() => 'cs');
	document.body.style.padding = '16px';
	const provider = 'W'.repeat(128);
	const configuration = { ...config, keyProviders: [config.provider, provider] };
	const screen = await render(AssistantConfiguration, {
		config: configuration,
		settings: { isEnabled: true, availability: 'Available', configuration }
	});
	const revoke = screen.getByRole('button', { name: m.admin_assistant_revokeNamed({ provider }) });
	await revoke.click();
	await expect.element(screen.getByRole('button', { name: m.common_cancel() })).toHaveFocus();
	expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(320);
	await userEvent.keyboard('{Enter}');
	await expect.element(revoke).toHaveFocus();
});

it('binds the first key to the chosen provider without enabling chat or contacting it', async () => {
	const put = vi
		.spyOn(browserClient, 'PUT')
		.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
			ReturnType<typeof browserClient.PUT>
		>);
	const post = vi.spyOn(browserClient, 'POST');
	vi.spyOn(toast, 'success').mockReturnValue('toast');
	const initial = { ...config, provider: '', selectedModel: '', hasKey: false, keyProviders: [] };
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: false, availability: 'NotConfigured', configuration: initial }
	});
	await expect
		.element(screen.getByRole('heading', { name: m.admin_assistant_setupTitle() }))
		.toBeVisible();
	expect(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }).query()).toBeNull();
	expect(document.getElementById('assistant-key')).toBeNull();
	expect(document.getElementById('assistant-model')).toBeNull();
	const picker = screen.getByLabelText('Provider', { exact: true });
	await picker.click();
	await userEvent.keyboard('{Home}{Enter}');
	await screen.getByLabelText('New API key for Gateway').fill('discard-this');
	await picker.click();
	await userEvent.keyboard('{End}{Enter}');
	const input = screen.getByLabelText('New API key for Second');
	await expect.element(input).toHaveValue('');
	await input.fill('fixture-key');
	await screen.getByRole('button', { name: m.admin_assistant_saveFirst() }).click();
	expect(put).toHaveBeenCalledExactlyOnceWith('/api/v1/admin/assistant/configuration', {
		body: {
			provider: 'Second',
			model: 'second-model',
			apiKey: 'fixture-key',
			revision: config.revision
		}
	});
	expect(post).not.toHaveBeenCalled();
	await expect.element(input).toHaveValue('');
});

it.each([
	{ width: 320, locale: 'cs' },
	{ width: 1280, locale: 'en' }
] as const)('guides first setup in $locale at $width px', async ({ width, locale }) => {
	await page.viewport(width, 800);
	overwriteGetLocale(() => locale);
	document.documentElement.dataset.palette = 'iris';
	document.body.style.padding = width < 640 ? '16px' : '36px';
	const initial = {
		...config,
		provider: '',
		selectedModel: '',
		hasKey: false,
		keyProviders: [],
		usedToday: 0,
		providers: { Anthropic: ['claude-haiku-4-5-20251001'], OpenAI: ['gpt-4.1-mini'] }
	};
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: false, availability: 'NotConfigured', configuration: initial }
	});
	await expect.element(screen.getByText(m.admin_assistant_setupHint())).toBeVisible();
	const picker = screen.getByLabelText(m.admin_assistant_provider(), { exact: true });
	await expect.element(picker).toBeEnabled();
	await document.fonts.ready;
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1')
		await page.screenshot({ path: '../../../../test-results/workspace/setup-' + locale + '.png' });
	await picker.click();
	await userEvent.keyboard('{Home}{Enter}');
	await expect
		.element(screen.getByLabelText(m.admin_assistant_key({ provider: 'Anthropic' })))
		.toBeEnabled();
	await expect.element(screen.getByRole('listbox')).not.toBeInTheDocument();
	const { violations } = await axe.run(document.body);
	expect(
		violations.filter((v) => v.impact === 'critical' || v.impact === 'serious').map((v) => v.id)
	).toEqual([]);
	expect(document.documentElement.scrollWidth).toBeLessThanOrEqual(width);
	if (import.meta.env.VITE_WORKSPACE_SCREENSHOTS === '1')
		await page.screenshot({
			path: '../../../../test-results/workspace/setup-selected-' + locale + '.png'
		});
});

it('keeps the server restriction visible instead of offering first setup', async () => {
	const initial = { ...config, provider: '', selectedModel: '', hasKey: false, keyProviders: [] };
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: false, availability: 'DisabledByEnvironment', configuration: initial }
	});
	await expect
		.element(screen.getByText(m.admin_assistant_status_disabledByEnvironment()))
		.toBeVisible();
	await expect
		.element(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.toBeDisabled();
	expect(screen.getByText(m.admin_assistant_setupHint()).query()).toBeNull();
});

it('allows turning off a stored switch even without a connection', async () => {
	const initial = { ...config, provider: '', selectedModel: '', hasKey: false, keyProviders: [] };
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: true, availability: 'NotConfigured', configuration: initial }
	});
	await expect
		.element(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.toBeEnabled();
	await expect
		.element(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.toBeChecked();
});

it('focuses the off switch when the first saved revision replaces setup', async () => {
	vi.spyOn(browserClient, 'PUT').mockResolvedValue({
		response: new Response(null, { status: 204 })
	} as Awaited<ReturnType<typeof browserClient.PUT>>);
	vi.spyOn(toast, 'success').mockReturnValue('ok');
	const initial = {
		...config,
		provider: '',
		selectedModel: '',
		hasKey: false,
		keyProviders: [],
		revision: 'initial'
	};
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: false, availability: 'NotConfigured', configuration: initial }
	});
	vi.mocked(refreshAll).mockImplementationOnce(async () => {
		await screen.unmount();
		await show({ isEnabled: false, availability: 'TurnedOff' });
	});
	await screen.getByLabelText('Provider', { exact: true }).click();
	await userEvent.keyboard('{Home}{Enter}');
	const field = screen.getByLabelText('New API key for Gateway');
	await expect.element(field).toHaveAccessibleDescription(m.admin_assistant_firstKey());
	await field.fill('test-only');
	await userEvent.keyboard('{Enter}');
	await expect
		.element(page.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.toHaveFocus();
	await expect
		.element(page.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.not.toBeChecked();
});

it.each([false, true])(
	'changes only the personal-key policy from %s using the reviewed revision',
	async (enabled) => {
		const put = vi
			.spyOn(browserClient, 'PUT')
			.mockResolvedValue({ response: new Response(null, { status: 204 }) } as Awaited<
				ReturnType<typeof browserClient.PUT>
			>);
		vi.spyOn(toast, 'success').mockReturnValue('ok');
		const initial = {
			...config,
			provider: '',
			selectedModel: '',
			hasKey: false,
			keyProviders: [],
			personalKeysEnabled: enabled
		};
		const screen = await render(AssistantConfiguration, {
			config: initial,
			settings: {
				isEnabled: false,
				availability: enabled ? 'TurnedOff' : 'NotConfigured',
				configuration: initial
			}
		});
		const toggle = screen.getByRole('switch', { name: m.admin_assistant_personalToggle() });
		await expect.element(toggle).toBeEnabled();
		if (enabled) {
			await expect
				.element(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
				.toBeEnabled();
			await expect.element(screen.getByText(m.admin_assistant_sharedHint())).toBeVisible();
		}
		await toggle.click();
		expect(put).toHaveBeenCalledExactlyOnceWith('/api/v1/admin/assistant/configuration', {
			body: { revision: config.revision, personalKeysEnabled: !enabled }
		});
	}
);

it('preserves the saved personal-key policy after a conflict', async () => {
	vi.spyOn(browserClient, 'PUT').mockResolvedValue({
		response: new Response(null, { status: 409 }),
		error: { status: 409, code: 'assistant_configuration_conflict' }
	} as Awaited<ReturnType<typeof browserClient.PUT>>);
	const error = vi.spyOn(toast, 'error').mockReturnValue('error');
	const screen = await show();
	const toggle = screen.getByRole('switch', { name: m.admin_assistant_personalToggle() });
	await toggle.click();
	expect(error).toHaveBeenCalledWith(m.error_assistant_configurationConflict());
	await expect.element(toggle).toHaveAttribute('aria-checked', 'false');
	await expect.element(toggle).toBeEnabled();
});

it('protects the first provider selection until the administrator cancels', async () => {
	const put = vi.spyOn(browserClient, 'PUT');
	const initial = { ...config, provider: '', selectedModel: '', hasKey: false, keyProviders: [] };
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: false, availability: 'NotConfigured', configuration: initial }
	});
	const picker = screen.getByLabelText(m.admin_assistant_provider(), { exact: true });
	await picker.click();
	await userEvent.keyboard('{Home}{Enter}');
	const toggle = screen.getByRole('switch', { name: m.admin_assistant_personalToggle() });
	await expect.element(toggle).toBeDisabled();
	await expect.element(toggle).toHaveAccessibleDescription(m.admin_assistant_personalPending());
	await screen.getByRole('button', { name: m.common_cancel() }).click();
	await expect.element(picker).toHaveFocus();
	await expect.element(toggle).toBeEnabled();
	expect(put).not.toHaveBeenCalled();
});

it('explains the server restriction on personal credentials', async () => {
	const initial = { ...config, canEnablePersonalKeys: false };
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: true, availability: 'Available', configuration: initial }
	});
	const toggle = screen.getByRole('switch', { name: m.admin_assistant_personalToggle() });
	await expect.element(toggle).toBeDisabled();
	await expect.element(toggle).toHaveAccessibleDescription(m.admin_assistant_personalLocked());
});

it('keeps the platform switch available with only workspace billing and exposes no workspace inventory', async () => {
	const initial = {
		...config,
		provider: '',
		selectedModel: '',
		hasKey: false,
		keyProviders: [],
		workspaceKeysAllowed: true
	};
	const get = vi.spyOn(browserClient, 'GET');
	const screen = await render(AssistantConfiguration, {
		config: initial,
		settings: { isEnabled: false, availability: 'TurnedOff', configuration: initial }
	});
	await expect
		.element(screen.getByRole('switch', { name: m.admin_assistant_switchLabel() }))
		.toBeEnabled();
	await expect.element(screen.getByText(m.admin_assistant_workspacePolicy())).toBeVisible();
	await expect.element(screen.getByText(m.admin_assistant_sharedHint())).toBeVisible();
	expect(get).not.toHaveBeenCalled();
});
