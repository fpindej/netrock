import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { ConnectedAccountsCard } from '#lib/components/oauth';
import { toast } from '#lib/components/ui/sonner';

const providers = [
	{ name: 'Google', displayName: 'Google' },
	{ name: 'GitHub', displayName: 'GitHub' },
	{ name: 'Discord', displayName: 'Discord' }
];
const passwordHint = 'Set a password before disconnecting your only sign-in method.';

function result(status: number, data?: unknown) {
	return { response: new Response(null, { status }), data } as never;
}

describe('ConnectedAccountsCard', () => {
	let get: MockInstance<typeof browserClient.GET>;
	let post: MockInstance<typeof browserClient.POST>;
	let toastSuccess: MockInstance<typeof toast.success>;
	let toastError: MockInstance<typeof toast.error>;

	beforeEach(() => {
		get = vi.spyOn(browserClient, 'GET').mockResolvedValue(result(200, providers));
		post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('Unexpected POST'));
		toastSuccess = vi.spyOn(toast, 'success').mockReturnValue('toast');
		toastError = vi.spyOn(toast, 'error').mockReturnValue('toast');
	});

	async function renderCard(linkedProviders: string[], hasPassword: boolean) {
		const screen = await render(ConnectedAccountsCard, { linkedProviders, hasPassword });
		return {
			screen,
			connect: screen.getByRole('button', { name: 'Connect', exact: true }),
			disconnect: screen.getByRole('button', { name: 'Disconnect', exact: true }),
			hint: screen.getByText(passwordHint)
		};
	}

	it('blocks disconnecting the only provider of a user without a password', async () => {
		const { connect, disconnect, hint } = await renderCard(['Google'], false);

		await expect.element(disconnect).toBeDisabled();
		await expect.element(hint).toBeVisible();
		expect(connect.elements()).toHaveLength(2);
	});

	it.each([
		{ name: 'the user has a password', linked: ['Google'], hasPassword: true },
		{ name: 'another provider is linked', linked: ['Google', 'GitHub'], hasPassword: false }
	])('allows disconnecting when $name', async ({ linked, hasPassword }) => {
		const { disconnect, hint } = await renderCard(linked, hasPassword);

		await expect.element(disconnect.first()).toBeEnabled();
		expect(disconnect.elements()).toHaveLength(linked.length);
		await expect.element(disconnect.last()).toBeEnabled();
		await expect.element(hint).not.toBeInTheDocument();
	});

	it('disables every button while a provider is loading and recovers when linking fails', async () => {
		const session = Promise.withResolvers<never>();
		const { screen, connect, disconnect } = await renderCard(['Google'], true);
		await expect.element(disconnect).toBeEnabled();
		get.mockReturnValue(session.promise);

		await connect.first().click();

		await expect.element(connect.first()).toBeDisabled();
		await expect.element(connect.last()).toBeDisabled();
		await expect.element(disconnect).toBeDisabled();
		expect(screen.getByRole('button').elements()).toHaveLength(3);
		expect(get).toHaveBeenLastCalledWith('/api/users/me');

		session.resolve(result(500));

		await expect.element(connect.first()).toBeEnabled();
		await expect.element(connect.last()).toBeEnabled();
		await expect.element(disconnect).toBeEnabled();
		expect(toastError).toHaveBeenCalledExactlyOnceWith('Failed to start external sign-in');
	});

	it('updates the linked providers after a confirmed disconnect', async () => {
		post.mockResolvedValue(result(204));
		const { screen, connect, disconnect, hint } = await renderCard(['Google', 'GitHub'], false);

		await disconnect.first().click();
		const dialog = screen.getByRole('dialog', { name: 'Disconnect Account' });
		await expect.element(dialog).toMatchTextContent('disconnect Google?');
		await dialog.getByRole('button', { name: 'Disconnect', exact: true }).click();

		await expect.element(dialog).not.toBeInTheDocument();
		expect(post).toHaveBeenCalledExactlyOnceWith('/api/auth/external/unlink', {
			body: { provider: 'Google' }
		});
		expect(toastSuccess).toHaveBeenCalledExactlyOnceWith('Account disconnected successfully.');
		// GitHub is now the only sign-in method left.
		await expect.element(disconnect).toBeDisabled();
		await expect.element(hint).toBeVisible();
		expect(connect.elements()).toHaveLength(2);
	});
});
