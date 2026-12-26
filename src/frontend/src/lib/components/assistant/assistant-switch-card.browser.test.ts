import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { AssistantSwitchCard } from '#lib/components/assistant';
import { toast } from '#lib/components/ui/sonner';
import type { AssistantSettings } from '#lib/types';

type PutResult = Awaited<ReturnType<typeof browserClient.PUT>>;

function settings(overrides: Partial<AssistantSettings> = {}): AssistantSettings {
	return {
		isEnabled: false,
		availability: 'TurnedOff',
		model: 'claude-test',
		updatedAt: null,
		...overrides
	};
}

describe('AssistantSwitchCard', () => {
	let put: MockInstance<typeof browserClient.PUT>;

	beforeEach(() => {
		put = vi.spyOn(browserClient, 'PUT').mockRejectedValue(new Error('Unexpected PUT'));
		vi.spyOn(toast, 'success').mockReturnValue('toast');
	});

	it('turns the assistant on with a labelled switch', async () => {
		put.mockResolvedValue({
			response: new Response(null, { status: 204 })
		} as unknown as PutResult);
		const screen = await render(AssistantSwitchCard, { settings: settings() });
		const toggle = screen.getByRole('switch', { name: 'Help assistant' });
		await expect.element(toggle).not.toBeChecked();
		await expect
			.element(screen.getByText('Off. Users see no assistant and nothing is sent to the provider.'))
			.toBeInTheDocument();

		await toggle.click();

		expect(put).toHaveBeenCalledWith('/api/v1/admin/assistant', { body: { isEnabled: true } });
		expect(toast.success).toHaveBeenCalledWith('Assistant turned on');
	});

	it('turns the assistant off', async () => {
		put.mockResolvedValue({
			response: new Response(null, { status: 204 })
		} as unknown as PutResult);
		const screen = await render(AssistantSwitchCard, {
			settings: settings({ isEnabled: true, availability: 'Available' })
		});

		await screen.getByRole('switch', { name: 'Help assistant' }).click();

		expect(put).toHaveBeenCalledWith('/api/v1/admin/assistant', { body: { isEnabled: false } });
	});

	it.each([
		['NotConfigured', 'Unavailable: no provider key or model is configured on the server.'],
		[
			'DisabledByEnvironment',
			'Unavailable: the server configuration disables the assistant. This switch cannot override it.'
		]
	] as const)('cannot be turned on while %s and says why', async (availability, reason) => {
		const screen = await render(AssistantSwitchCard, { settings: settings({ availability }) });

		await expect.element(screen.getByRole('switch', { name: 'Help assistant' })).toBeDisabled();
		await expect.element(screen.getByText(reason)).toBeInTheDocument();
	});

	it('still lets a stored switch be turned off while the environment blocks it', async () => {
		const screen = await render(AssistantSwitchCard, {
			settings: settings({ isEnabled: true, availability: 'DisabledByEnvironment' })
		});

		await expect.element(screen.getByRole('switch', { name: 'Help assistant' })).toBeEnabled();
		await expect
			.element(screen.getByText('The switch is on, but it has no effect', { exact: false }))
			.toBeInTheDocument();
	});

	it('shows a refusal from the server and keeps the stored state', async () => {
		put.mockResolvedValue({
			error: { status: 400, code: 'assistant_not_configured' },
			response: new Response(null, { status: 400 })
		} as unknown as PutResult);
		const screen = await render(AssistantSwitchCard, { settings: settings() });
		const toggle = screen.getByRole('switch', { name: 'Help assistant' });

		await toggle.click();

		await expect
			.element(
				screen.getByText(
					'Configure a provider key and model on the server before turning the assistant on.'
				)
			)
			.toBeInTheDocument();
		await expect.element(toggle).not.toBeChecked();
	});
});
