import { expect, it } from 'vitest';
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
