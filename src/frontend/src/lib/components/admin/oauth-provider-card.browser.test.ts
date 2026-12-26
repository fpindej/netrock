import { expect, it, vi } from 'vitest';
import { browserClient } from '#lib/api';
import { toast } from '#lib/components/ui/sonner';
import { render } from 'vitest-browser-svelte';
import OAuthProviderCard from './OAuthProviderCard.svelte';

async function openProvider(hasClientSecret: boolean) {
	const screen = await render(OAuthProviderCard, {
		provider: {
			provider: 'Google',
			displayName: 'Google',
			isEnabled: false,
			clientId: 'original',
			hasClientSecret,
			source: 'database',
			version: '1'
		},
		canManage: true
	});
	await screen.getByText('Google', { exact: true }).click();
	return { screen, test: screen.getByRole('button', { name: 'Test Connection' }) };
}

it('does not test incomplete saved credentials', async () => {
	const { test } = await openProvider(false);
	await expect.element(test).toBeDisabled();
});

it('only enables connection testing when the form matches saved credentials', async () => {
	const { screen, test } = await openProvider(true);
	await expect.element(test).toBeEnabled();
	const id = screen.getByLabelText('Client ID');
	await id.fill('edited');
	await expect.element(test).toBeDisabled();
	await expect.element(screen.getByText('Unsaved changes')).toBeVisible();
	await id.fill('original');
	await expect.element(test).toBeEnabled();
	await screen.getByLabelText('Client Secret').fill('unsaved');
	await expect.element(test).toBeDisabled();
});

it('discards unsaved credentials and prevents a pending disable after losing manage access', async () => {
	const provider = {
		provider: 'Google',
		displayName: 'Google',
		isEnabled: true,
		clientId: 'saved',
		hasClientSecret: true,
		source: 'database',
		version: '1'
	};
	const count = Promise.withResolvers<unknown>();
	const get = vi.spyOn(browserClient, 'GET').mockReturnValue(count.promise as never);
	const put = vi.spyOn(browserClient, 'PUT').mockRejectedValue(new Error('unexpected save'));
	const screen = await render(OAuthProviderCard, { provider, canManage: true });
	await screen.getByText('Google', { exact: true }).click();
	await screen.getByLabelText('Client Secret').fill('synthetic');
	await screen.getByRole('switch').click();
	await screen.getByRole('button', { name: 'Save', exact: true }).click();
	expect(get).toHaveBeenCalledOnce();
	await screen.rerender({ provider, canManage: false });
	count.resolve({ response: new Response(), data: { count: 0 } });
	await expect.element(screen.getByLabelText('Client Secret')).toHaveValue('');
	await expect.element(screen.getByRole('switch')).toBeChecked();
	await expect.element(screen.getByRole('switch')).toBeDisabled();
	expect(screen.getByRole('button', { name: 'Save' }).query()).toBeNull();
	await screen.rerender({ provider, canManage: true });
	await expect.element(screen.getByRole('button', { name: 'Save', exact: true })).toBeDisabled();
	expect(put).not.toHaveBeenCalled();
});

it('allows a retry after a rejected test and hides provider diagnostics', async () => {
	const error = vi.spyOn(toast, 'error').mockReturnValue('');
	const post = vi
		.spyOn(browserClient, 'POST')
		.mockRejectedValueOnce(new Error('offline'))
		.mockResolvedValueOnce({
			response: new Response(null, { status: 400 }),
			error: { detail: 'synthetic-secret' }
		} as never);
	const { test } = await openProvider(true);
	await test.click();
	await expect.element(test).toBeEnabled();
	await test.click();
	expect(post).toHaveBeenCalledTimes(2);
	expect(error.mock.calls).toEqual([['Connection test failed.'], ['Connection test failed.']]);
});

it('uses local field messages when a validation response echoes credentials', async () => {
	vi.spyOn(browserClient, 'PUT').mockResolvedValueOnce({
		response: new Response(null, { status: 400 }),
		error: { errors: { ClientSecret: ['synthetic-secret'] } }
	} as never);
	const { screen } = await openProvider(true);
	await screen.getByLabelText('Client Secret').fill('synthetic-secret');
	await screen.getByRole('button', { name: 'Save', exact: true }).click();
	await expect.element(screen.getByText('Check this credential and try again.')).toBeVisible();
	expect(document.body.textContent).not.toContain('synthetic-secret');
});
