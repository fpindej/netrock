import { describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import ForgotPasswordForm from './ForgotPasswordForm.svelte';
import RegisterForm from './RegisterForm.svelte';
import { getTurnstileSize } from './turnstile-size';

vi.mock('#lib/components/layout', () => ({
	ThemeToggle: () => undefined,
	LanguageSelector: () => undefined
}));

describe('getTurnstileSize', () => {
	it.each([
		[222, 'compact'],
		[262, 'compact'],
		[299, 'compact'],
		[300, 'flexible'],
		[334, 'flexible']
	])('fits a %ipx column with the %s widget', (width, size) => {
		expect(getTurnstileSize(width)).toBe(size);
	});
});

describe('auth forms with Turnstile', () => {
	it.each([
		['register', RegisterForm],
		['forgot password', ForgotPasswordForm]
	])('lets the %s column shrink below the widget width', (_, form) => {
		const { body } = render(form, { props: { turnstileSiteKey: 'key' } });

		expect(body).toMatch(/<div id="main-content"[^>]*class="[^"]*\bmin-w-0\b/);
		expect(body).toMatch(/<div class="w-full min-w-0\b[^"]*"><\/div>/);
	});
});
