import { describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { OAuthProviderButton } from '#lib/components/oauth';

describe('OAuthProviderButton', () => {
	it('calls onclick when clicked', async () => {
		const onclick = vi.fn();
		const screen = await render(OAuthProviderButton, {
			provider: 'GitHub',
			displayName: 'GitHub',
			onclick
		});

		await screen.getByRole('button', { name: 'Continue with GitHub' }).click();

		expect(onclick).toHaveBeenCalledOnce();
	});

	it('ignores clicks while disabled', async () => {
		const onclick = vi.fn();
		const screen = await render(OAuthProviderButton, {
			provider: 'GitHub',
			displayName: 'GitHub',
			disabled: true,
			onclick
		});
		const button = screen.getByRole('button', { name: 'Continue with GitHub' });

		await expect.element(button).toBeDisabled();
		await button.click({ force: true });

		expect(onclick).not.toHaveBeenCalled();
	});

	it('replaces the provider icon with a spinner while loading', async () => {
		const props = { provider: 'GitHub', displayName: 'GitHub' };
		const screen = await render(OAuthProviderButton, props);
		const button = screen.getByRole('button', { name: 'Continue with GitHub' });
		expect(button.element().querySelector('.animate-spin')).toBeNull();

		await screen.rerender({ ...props, loading: true });

		expect(button.element().querySelectorAll('svg')).toHaveLength(1);
		expect(button.element().querySelector('.animate-spin')).not.toBeNull();
	});
});
