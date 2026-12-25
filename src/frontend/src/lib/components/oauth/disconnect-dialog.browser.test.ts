import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { DisconnectDialog } from '#lib/components/oauth';
import { toast } from '#lib/components/ui/sonner';

describe('DisconnectDialog', () => {
	let post: MockInstance<typeof browserClient.POST>;
	let toastSuccess: MockInstance<typeof toast.success>;
	let toastError: MockInstance<typeof toast.error>;

	beforeEach(() => {
		post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('Unexpected POST'));
		toastSuccess = vi.spyOn(toast, 'success').mockReturnValue('toast');
		toastError = vi.spyOn(toast, 'error').mockReturnValue('toast');
	});

	async function renderDialog() {
		const onDisconnected = vi.fn();
		const screen = await render(DisconnectDialog, {
			open: true,
			provider: 'GitHub',
			displayName: 'GitHub Enterprise',
			onDisconnected
		});
		const dialog = screen.getByRole('dialog', { name: 'Disconnect Account' });
		return {
			dialog,
			confirm: dialog.getByRole('button', { name: 'Disconnect', exact: true }),
			cancel: dialog.getByRole('button', { name: 'Cancel', exact: true }),
			onDisconnected
		};
	}

	it('closes without a request when cancelled', async () => {
		const { dialog, cancel, onDisconnected } = await renderDialog();
		await expect.element(dialog).toMatchTextContent('disconnect GitHub Enterprise?');

		await cancel.click();

		await expect.element(dialog).not.toBeInTheDocument();
		expect(post).not.toHaveBeenCalled();
		expect(onDisconnected).not.toHaveBeenCalled();
	});

	it('unlinks the provider, then closes and reports success', async () => {
		const unlink = Promise.withResolvers<never>();
		post.mockReturnValue(unlink.promise);
		const { dialog, confirm, cancel, onDisconnected } = await renderDialog();

		await confirm.click();

		await expect.element(confirm).toBeDisabled();
		await expect.element(cancel).toBeDisabled();
		expect(post).toHaveBeenCalledExactlyOnceWith('/api/auth/external/unlink', {
			body: { provider: 'GitHub' }
		});
		expect(onDisconnected).not.toHaveBeenCalled();

		unlink.resolve({ response: new Response(null, { status: 204 }) } as never);

		await expect.element(dialog).not.toBeInTheDocument();
		expect(toastSuccess).toHaveBeenCalledExactlyOnceWith('Account disconnected successfully.');
		expect(toastError).not.toHaveBeenCalled();
		expect(onDisconnected).toHaveBeenCalledOnce();
	});

	it.each([
		{
			name: 'an error response',
			unlink: () =>
				Promise.resolve({
					response: new Response(null, { status: 400 }),
					error: { status: 400, code: 'external_auth_provider_not_linked' }
				} as never),
			toastArgs: [
				'Failed to disconnect account',
				{ description: 'This provider is not connected to your account.' }
			]
		},
		{
			name: 'a network failure',
			unlink: () => Promise.reject(new TypeError('Failed to fetch')),
			toastArgs: ['Failed to disconnect account']
		}
	])('stays open and shows an error toast after $name', async ({ unlink, toastArgs }) => {
		post.mockImplementation(unlink);
		const { dialog, confirm, onDisconnected } = await renderDialog();

		await confirm.click();

		await vi.waitFor(() => expect(toastError).toHaveBeenCalledOnce());
		expect(toastError.mock.calls[0]).toEqual(toastArgs);
		await expect.element(confirm).toBeEnabled();
		await expect.element(dialog).toBeVisible();
		expect(toastSuccess).not.toHaveBeenCalled();
		expect(onDisconnected).not.toHaveBeenCalled();
	});
});
