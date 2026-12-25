import { beforeEach, describe, expect, it, vi, type MockInstance } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { browserClient } from '#lib/api';
import { OAuthProviderButtons } from '#lib/components/oauth';
import { toast } from '#lib/components/ui/sonner';

const providers = [
	{ name: 'Google', displayName: 'Google' },
	{ name: 'GitHub', displayName: 'GitHub Enterprise' }
];

function result(status: number, data?: unknown) {
	return { response: new Response(null, { status }), data } as never;
}

describe('OAuthProviderButtons', () => {
	let get: MockInstance<typeof browserClient.GET>;
	let post: MockInstance<typeof browserClient.POST>;
	let toastError: MockInstance<typeof toast.error>;

	beforeEach(() => {
		get = vi.spyOn(browserClient, 'GET').mockResolvedValue(result(200, providers));
		post = vi.spyOn(browserClient, 'POST').mockRejectedValue(new Error('Unexpected POST'));
		toastError = vi.spyOn(toast, 'error').mockReturnValue('toast');
	});

	it('renders one button per provider', async () => {
		const screen = await render(OAuthProviderButtons);

		await expect
			.element(screen.getByRole('button', { name: 'Continue with Google' }))
			.toBeVisible();
		await expect
			.element(screen.getByRole('button', { name: 'Continue with GitHub Enterprise' }))
			.toBeVisible();
		expect(screen.getByRole('button').elements()).toHaveLength(2);
		expect(get).toHaveBeenCalledExactlyOnceWith('/api/auth/external/providers');
	});

	it.each([
		{ name: 'the list is empty', load: () => Promise.resolve(result(200, [])) },
		// The body carries providers so that only the status can keep the buttons hidden.
		{ name: 'the response is an error', load: () => Promise.resolve(result(500, providers)) },
		{ name: 'the network fails', load: () => Promise.reject(new TypeError('Failed to fetch')) }
	])('renders nothing when $name', async ({ load }) => {
		get.mockImplementation(load);
		const { container } = await render(OAuthProviderButtons);

		expect(get).toHaveBeenCalledOnce();
		// A new task starts only after the settled request and its state update have been processed.
		await new Promise((resolve) => setTimeout(resolve));

		expect(container.childElementCount).toBe(0);
	});

	it('disables every button while a challenge is in flight and recovers when it fails', async () => {
		const challenge = Promise.withResolvers<never>();
		post.mockReturnValue(challenge.promise);
		const screen = await render(OAuthProviderButtons);
		const google = screen.getByRole('button', { name: 'Continue with Google' });
		const github = screen.getByRole('button', { name: 'Continue with GitHub Enterprise' });

		await github.click();

		await expect.element(google).toBeDisabled();
		await expect.element(github).toBeDisabled();
		expect(github.element().querySelector('.animate-spin')).not.toBeNull();
		expect(google.element().querySelector('.animate-spin')).toBeNull();
		expect(post).toHaveBeenCalledExactlyOnceWith('/api/auth/external/challenge', {
			body: { provider: 'GitHub', redirectUri: `${window.location.origin}/oauth/callback` }
		});

		challenge.resolve(result(400));

		await expect.element(google).toBeEnabled();
		await expect.element(github).toBeEnabled();
		expect(toastError).toHaveBeenCalledExactlyOnceWith('Failed to start external sign-in');
	});
});
