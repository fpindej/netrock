import { expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import TwoFactorStep from './TwoFactorStep.svelte';

it('clears partial codes and focuses the active login method when switching', async () => {
	const screen = await render(TwoFactorStep, {
		challengeToken: 'test',
		onBack: vi.fn(),
		onSuccess: vi.fn()
	});
	const otp = screen.getByLabelText('Authentication code');
	await otp.fill('123');
	await screen.getByRole('button', { name: 'Use a recovery code instead' }).click();
	const recovery = screen.getByLabelText('Recovery code');
	await expect.element(recovery).toHaveFocus();
	await recovery.fill('partial');
	await screen.getByRole('button', { name: 'Back to authentication code' }).click();
	await expect.element(otp).toHaveFocus();
	await expect.element(otp).toHaveValue('');
	await screen.getByRole('button', { name: 'Use a recovery code instead' }).click();
	await expect.element(recovery).toHaveValue('');
});
