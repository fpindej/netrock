import { afterEach, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { page, userEvent } from 'vitest/browser';
import { healthState } from '#lib/state';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import * as m from '#lib/paraglide/messages';
import Recovery from './test-fixtures/Recovery.svelte';
import '../../../styles/index.css';

const original = getLocale;
const post = vi.hoisted(() => vi.fn());
vi.mock('#lib/api/client.ts', () => ({
	createApiClient: () => ({ POST: post }),
	browserClient: { GET: async () => ({ data: [], response: new Response() }), POST: post }
}));
afterEach(() => {
	healthState.checked = false;
	healthState.online = false;
	post.mockReset();
	overwriteGetLocale(original);
	document.documentElement.classList.remove('dark');
});

it('keeps login input through an outage and does not submit while offline', async () => {
	await page.viewport(320, 640);
	healthState.checked = true;
	healthState.online = false;
	const screen = await render(Recovery, {});
	const email = screen.getByLabelText(m.auth_login_email());
	await email.fill('ada@example.com');
	await screen.getByLabelText(m.auth_login_password(), { exact: true }).fill('Sample12345');
	await expect
		.element(screen.getByRole('button', { name: m.auth_login_apiOffline() }))
		.toBeDisabled();
	await userEvent.keyboard('{Enter}');
	expect(post).not.toHaveBeenCalled();
	healthState.online = true;
	const signIn = screen.getByRole('button', { name: m.auth_login_submit(), exact: true });
	await expect.element(signIn).toBeEnabled();
	await vi.waitFor(() =>
		expect(signIn.element().getBoundingClientRect().height).toBeGreaterThanOrEqual(44)
	);
	await expect.element(email).toHaveValue('ada@example.com');
	expect(document.documentElement.scrollWidth).toBe(320);
});

it('gives a Czech invitation recovery path instead of a reset link', async () => {
	await page.viewport(320, 568);
	overwriteGetLocale(() => 'cs');
	document.documentElement.classList.add('dark');
	const screen = await render(Recovery, { invited: true });
	await expect
		.element(screen.getByRole('heading', { name: m.auth_resetPassword_errorTitle() }))
		.toBeVisible();
	await expect.element(screen.getByText(m.auth_resetPassword_errorContactAdmin())).toBeVisible();
	await expect
		.element(screen.getByRole('link', { name: m.common_backToLogin() }))
		.toHaveAttribute('href', '/login');
	expect(document.querySelector('input[type=password],a[href="/forgot-password"]')).toBeNull();
	expect(document.documentElement.scrollWidth).toBe(320);
});
