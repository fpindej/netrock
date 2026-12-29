import { MOCK_USER } from '../../../test-utils';
import { afterEach, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { page, userEvent } from 'vitest/browser';
import { goto, refreshAll } from '$app/navigation';
import { page as appPage } from '$app/state';
import { toast } from '#lib/components/ui/sonner';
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
	appPage.data.user = null;
	vi.mocked(refreshAll).mockReset();
	vi.mocked(goto).mockReset();
	overwriteGetLocale(original);
	document.documentElement.classList.remove('dark');
});

it('keeps sign-in visible until the session refresh finishes', async () => {
	const success = vi.spyOn(toast, 'success').mockReturnValue(1);
	const refresh = Promise.withResolvers<void>();
	vi.mocked(refreshAll).mockReturnValueOnce(refresh.promise);
	post.mockResolvedValueOnce({ data: {}, response: new Response() });
	const screen = await render(Recovery, {});
	await screen.getByLabelText(m.auth_login_email()).fill('ada@example.com');
	await screen.getByLabelText(m.auth_login_password(), { exact: true }).fill('Sample12345');
	const submit = screen.getByRole('button', { name: m.auth_login_submit(), exact: true });
	await submit.click();
	try {
		await vi.waitFor(() => expect(refreshAll).toHaveBeenCalled());
		await expect.element(submit).toBeDisabled();
		await expect.element(submit).toBeVisible();
		for (let node: Element | null = submit.element(); node; node = node.parentElement) {
			expect(getComputedStyle(node).opacity).not.toBe('0');
			expect(getComputedStyle(node).animationName).toBe('none');
		}
		expect(success).not.toHaveBeenCalled();
		appPage.data.user = MOCK_USER;
	} finally {
		refresh.resolve();
	}
	await vi.waitFor(() => expect(success).toHaveBeenCalledWith(m.auth_login_success()));
	expect(goto).not.toHaveBeenCalled();
});

it.each([
	['http:', m.auth_login_sessionHttp],
	['https:', m.auth_login_sessionMissing]
] as const)(
	'explains a missing session on %s after accepting credentials',
	async (protocol, message) => {
		const success = vi.spyOn(toast, 'success').mockReturnValue(1);
		post.mockResolvedValueOnce({ data: {}, response: new Response() });
		vi.spyOn(appPage.url, 'protocol', 'get').mockReturnValue(protocol);
		const screen = await render(Recovery, {});
		await screen.getByLabelText(m.auth_login_email()).fill('ada@example.com');
		const password = screen.getByLabelText(m.auth_login_password(), { exact: true });
		await password.fill('Sample12345');
		await screen.getByRole('button', { name: m.auth_login_submit(), exact: true }).click();
		await expect.element(screen.getByRole('alert')).toHaveTextContent(message());
		await expect.element(password).toHaveValue('');
		expect(success).not.toHaveBeenCalled();
		expect(goto).not.toHaveBeenCalled();
	}
);

it('returns to password sign-in when a successful two-factor challenge leaves no session', async () => {
	const success = vi.spyOn(toast, 'success').mockReturnValue(1);
	post
		.mockResolvedValueOnce({
			data: { requiresTwoFactor: true, challengeToken: 'challenge' },
			response: new Response()
		})
		.mockResolvedValueOnce({ response: new Response() });
	const screen = await render(Recovery, {});
	await screen.getByLabelText(m.auth_login_email()).fill('ada@example.com');
	const password = screen.getByLabelText(m.auth_login_password(), { exact: true });
	await password.fill('Sample12345');
	await screen.getByRole('button', { name: m.auth_login_submit(), exact: true }).click();
	const code = screen.getByLabelText(m.auth_twoFactor_codeLabel());
	await code.fill('123456');
	await expect.element(screen.getByRole('alert')).toHaveTextContent(m.auth_login_sessionHttp());
	await expect.element(code).not.toBeInTheDocument();
	await expect.element(password).toHaveValue('');
	await expect.element(screen.getByLabelText(m.auth_login_email())).toHaveValue('ada@example.com');
	expect(refreshAll).toHaveBeenCalledOnce();
	expect(success).not.toHaveBeenCalled();
});

it('lets the user correct a rejected sign-in without reloading the page', async () => {
	post.mockResolvedValueOnce({ response: new Response(null, { status: 401 }) });
	const screen = await render(Recovery, {});
	const email = screen.getByLabelText(m.auth_login_email());
	await email.fill('ada@example.com');
	await screen.getByLabelText(m.auth_login_password(), { exact: true }).fill('Sample12345');
	const submit = screen.getByRole('button', { name: m.auth_login_submit(), exact: true });
	await submit.click();
	await vi.waitFor(() => expect(post).toHaveBeenCalledOnce());
	await expect.element(submit).toBeEnabled();
	await expect.element(email).toHaveValue('ada@example.com');
	expect(refreshAll).not.toHaveBeenCalled();
	expect(goto).not.toHaveBeenCalled();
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
	const screen = await render(Recovery, { screen: 'reset', invited: true });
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

const member = {
	...MOCK_USER,
	roles: ['User'],
	permissions: [],
	hasAvatar: false,
	hasPassword: true,
	twoFactorEnabled: false,
	linkedProviders: []
};

it.each([true, false])(
	'focuses and clears a password mismatch (invitation %s)',
	async (invited) => {
		const screen = await render(Recovery, { screen: 'reset', token: 'example', invited });
		const confirmation = screen.getByLabelText(m.auth_resetPassword_confirmPassword(), {
			exact: true
		});
		await screen
			.getByLabelText(m.auth_resetPassword_newPassword(), { exact: true })
			.fill('Sample1234');
		await confirmation.fill('Sample1235');
		await screen
			.getByRole('button', {
				name: invited ? m.auth_setPassword_submit() : m.auth_resetPassword_submit()
			})
			.click();
		await expect.element(confirmation).toHaveFocus();
		await expect.element(confirmation).toHaveAttribute('aria-invalid', 'true');
		await confirmation.fill('Sample1234');
		await expect.element(confirmation).not.toHaveAttribute('aria-invalid', 'true');
		await expect.element(screen.getByText(m.auth_resetPassword_mismatch())).not.toBeInTheDocument();
		expect(post).not.toHaveBeenCalled();
	}
);

it('wraps a signed-in address inside a narrow invitation', async () => {
	await page.viewport(320, 568);
	const email = 'a'.repeat(60) + '@example.test';
	const screen = await render(Recovery, {
		screen: 'reset',
		invited: true,
		user: { ...member, email }
	});
	await expect.element(screen.getByText(email, { exact: false })).toBeVisible();
	expect(document.documentElement.scrollWidth).toBe(320);
});

it.each([true, false])(
	'shows one destination after verification (signed in %s)',
	async (signedIn) => {
		post.mockResolvedValue({ response: new Response() });
		const screen = await render(Recovery, {
			screen: 'verify',
			token: 'example',
			user: signedIn ? member : undefined
		});
		await expect
			.element(screen.getByRole('link'))
			.toHaveAttribute('href', signedIn ? '/dashboard' : '/login');
	}
);

it('offers useful verification recovery without exposing server details', async () => {
	post.mockResolvedValue({
		response: new Response(null, { status: 500 }),
		error: { detail: 'private' }
	});
	const screen = await render(Recovery, { screen: 'verify', token: 'example' });
	await expect
		.element(screen.getByRole('heading', { name: m.auth_verifyEmail_error() }))
		.toBeVisible();
	await expect.element(screen.getByRole('status')).toHaveTextContent(m.auth_verifyEmail_retry());
	expect(document.body.textContent).not.toContain('private');
});

it.each([true, false])(
	'returns to the right page after provider denial (signed in %s)',
	async (signedIn) => {
		const screen = await render(Recovery, {
			screen: 'callback',
			user: signedIn ? member : undefined
		});
		await expect.element(screen.getByText(m.oauth_callback_providerDenied())).toBeVisible();
		await expect
			.element(screen.getByRole('link'))
			.toHaveAttribute('href', signedIn ? '/settings' : '/login');
	}
);

it('retries a failed CAPTCHA load without losing the email', async () => {
	const append = document.head.appendChild.bind(document.head);
	const scriptSpy = vi.spyOn(document.head, 'appendChild').mockImplementation((element) => {
		if (element instanceof HTMLScriptElement && element.src.includes('/turnstile/')) {
			element.dispatchEvent(new Event('error'));
			return element;
		}
		return append(element);
	});
	try {
		const screen = await render(Recovery, { screen: 'forgot' });
		const input = screen.getByLabelText(m.auth_forgotPassword_email());
		await input.fill('ada@example.test');
		const submit = screen.getByRole('button', { name: m.auth_forgotPassword_submit() });
		await expect.element(submit).toBeDisabled();
		window.turnstile = {
			render: (_container, options) => {
				(options.callback as (token: string) => void)('example');
				return 'test';
			},
			remove: vi.fn(),
			reset: vi.fn()
		};
		await screen.getByRole('button', { name: m.error_tryAgain() }).click();
		await expect.element(input).toHaveValue('ada@example.test');
		await expect.element(submit).toBeEnabled();
		await expect.element(screen.getByRole('alert')).not.toBeInTheDocument();
		expect(post).not.toHaveBeenCalled();
	} finally {
		delete window.turnstile;
		scriptSpy.mockRestore();
	}
});

it('reuses a slow CAPTCHA download when retrying after the timeout', async () => {
	const scripts: HTMLScriptElement[] = [];
	const append = document.head.appendChild.bind(document.head);
	const spy = vi.spyOn(document.head, 'appendChild').mockImplementation((element) => {
		if (element instanceof HTMLScriptElement && element.src.includes('/turnstile/')) {
			scripts.push(element);
			return element;
		}
		return append(element);
	});
	try {
		vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
		const screen = await render(Recovery, { screen: 'forgot' });
		await vi.advanceTimersByTimeAsync(10001);
		vi.useRealTimers();
		const retry = screen.getByRole('button', { name: m.error_tryAgain() });
		await retry.click();
		expect(scripts).toHaveLength(1);
		scripts[0]?.dispatchEvent(new Event('error'));
		await expect.element(retry).toBeVisible();
		await expect
			.element(screen.getByRole('button', { name: m.auth_forgotPassword_submit() }))
			.toBeDisabled();
	} finally {
		vi.useRealTimers();
		spy.mockRestore();
	}
});
