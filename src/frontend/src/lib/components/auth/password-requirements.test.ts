import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import { ChangePasswordForm, SetPasswordForm } from '#lib/components/settings';
import * as m from '#lib/paraglide/messages';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { buttonMarkupFor } from '../../../test-utils';
import PasswordRequirements from './PasswordRequirements.svelte';
import RegisterForm from './RegisterForm.svelte';
import ResetPasswordForm from './ResetPasswordForm.svelte';

// AuthShell's toggles need a tooltip provider that only the root layout supplies.
vi.mock('#lib/components/layout', () => ({
	ThemeToggle: () => undefined,
	LanguageSelector: () => undefined
}));

const defaultGetLocale = getLocale;

afterEach(() => overwriteGetLocale(defaultGetLocale));

function renderChecklist(password: string) {
	const { body } = render(PasswordRequirements, { props: { id: 'rules', password } });
	const text = (html: string) =>
		html
			.replace(/<!--.*?-->|<[^>]+>/gs, '')
			.replace(/\s+/g, ' ')
			.trim();
	return {
		items: [...body.matchAll(/<li.*?<\/li>/gs)].map(([item]) => text(item)),
		live: text(/<p[^>]*aria-live="polite"[^>]*>.*?<\/p>/s.exec(body)?.[0] ?? 'missing')
	};
}

function inputMarkup(body: string, attribute: string): string {
	const input = [...body.matchAll(/<input[^>]*>/g)].find(([tag]) => tag.includes(attribute));
	return input?.[0] ?? '';
}

describe('PasswordRequirements', () => {
	it('lists every rule as not met and announces nothing before typing', () => {
		expect(renderChecklist('')).toEqual({
			items: [
				'6 to 255 characters, not met.',
				'A lowercase letter (a-z), not met.',
				'An uppercase letter (A-Z), not met.',
				'A digit (0-9), not met.'
			],
			live: ''
		});
	});

	it('updates each rule and the announced progress', () => {
		expect(renderChecklist('abc1')).toEqual({
			items: [
				'6 to 255 characters, not met.',
				'A lowercase letter (a-z), met.',
				'An uppercase letter (A-Z), not met.',
				'A digit (0-9), met.'
			],
			live: 'Password requirements met: 2 of 4'
		});
	});

	it('follows the active locale', () => {
		overwriteGetLocale(() => 'cs');

		expect(renderChecklist('Abc1')).toEqual({
			items: [
				'6 až 255 znaků, nesplněno.',
				'Malé písmeno (a-z), splněno.',
				'Velké písmeno (A-Z), splněno.',
				'Číslice (0-9), splněno.'
			],
			live: 'Splněné požadavky na heslo: 3 z 4'
		});
	});
});

describe('new-password fields', () => {
	const forms = [
		[
			'register',
			() => render(RegisterForm, { props: { turnstileSiteKey: 'key' } }).body,
			'name="password"',
			'password-requirements'
		],
		[
			'reset',
			() => render(ResetPasswordForm, { props: { token: 'token' } }).body,
			'id="newPassword"',
			'newPassword-requirements'
		],
		[
			'change',
			() => render(ChangePasswordForm).body,
			'id="newPassword"',
			'newPassword-requirements'
		],
		[
			'set',
			() => render(SetPasswordForm, { props: { onPasswordSet: () => undefined } }).body,
			'id="newPassword"',
			'newPassword-requirements'
		]
	] as const;

	it.each(forms)('describes the %s form input with the checklist', (_, renderForm, input, id) => {
		const body = renderForm();

		expect(inputMarkup(body, input)).toContain(`aria-describedby="${id}"`);
		expect(body.split(`id="${id}"`)).toHaveLength(2);
	});
});

describe('ChangePasswordForm', () => {
	it('leaves the current password without policy feedback', () => {
		const input = inputMarkup(render(ChangePasswordForm).body, 'id="currentPassword"');

		expect(input).toContain('autocomplete="current-password"');
		expect(input).not.toContain('aria-describedby');
		expect(input).not.toContain('minlength');
	});

	it('states the sign-out consequence next to the submit button', () => {
		const { body } = render(ChangePasswordForm);

		expect(body).toContain(m.settings_changePassword_signOutNotice());
		const submit = buttonMarkupFor(
			body.slice(body.indexOf('<button')),
			m.settings_changePassword_submit()
		);
		expect(submit).toContain('aria-describedby="changePassword-signOutNotice"');
	});
});
