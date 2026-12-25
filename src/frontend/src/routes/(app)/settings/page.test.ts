import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'svelte/server';
import type { ComponentProps } from 'svelte';
import { SetPasswordForm } from '#lib/components/settings';
import * as m from '#lib/paraglide/messages';
import { buttonMarkupFor, MOCK_USER } from '../../../test-utils';
import Page from './+page.svelte';

// Delete account, disable 2FA and regenerate codes are confirmed with the password, so a user who
// signed up through OAuth and has none gets them disabled, with a hint that leads to SetPasswordForm.

const form = vi.hoisted(() => ({ setPasswordOnRender: false }));

vi.mock('#lib/components/settings', async (importOriginal) => {
	const actual = await importOriginal<{ SetPasswordForm: typeof SetPasswordForm }>();
	const wrapped = (...args: Parameters<typeof SetPasswordForm>) => {
		// Stands in for a successful submit; the cards after the form render with the new state
		if (form.setPasswordOnRender) args[1].onPasswordSet();
		return actual.SetPasswordForm(...args);
	};
	return { ...actual, SetPasswordForm: wrapped };
});

const TWO_FACTOR_HINT_ID = 'twoFactorPasswordRequired';
const DELETE_HINT_ID = 'deleteAccountPasswordRequired';
const ACTIONS = [
	['Regenerate Recovery Codes', TWO_FACTOR_HINT_ID],
	['Disable 2FA', TWO_FACTOR_HINT_ID],
	['Delete Account', DELETE_HINT_ID]
] as const;

function renderPage(user: { hasPassword: boolean; twoFactorEnabled?: boolean }): string {
	const data = {
		user: { ...MOCK_USER, twoFactorEnabled: true, linkedProviders: ['Google'], ...user }
	} as unknown as ComponentProps<typeof Page>['data'];
	return render(Page, { props: { data } }).body;
}

/** The markup of the button around the last `label` in the body: card titles repeat some labels. */
function lastButtonMarkup(body: string, label: string): string {
	const start = body.lastIndexOf('<button', body.lastIndexOf(label));
	return buttonMarkupFor(body.slice(Math.max(start, 0)), label);
}

function isDisabled(markup: string): boolean {
	return /\sdisabled(=""|\s|>)/.test(markup);
}

afterEach(() => {
	form.setPasswordOnRender = false;
});

describe('settings page without a password', () => {
	it.each(ACTIONS)('disables %s and describes why', (label, hintId) => {
		const body = renderPage({ hasPassword: false });
		const markup = lastButtonMarkup(body, label);

		expect(isDisabled(markup)).toBe(true);
		expect(markup).toContain(`aria-describedby="${hintId}"`);
		expect(body).toContain(`id="${hintId}"`);
	});

	it('links each hint to the first field of the set password form', () => {
		const body = renderPage({ hasPassword: false });

		expect(body).toContain(m.settings_twoFactor_passwordRequiredHint());
		expect(body).toContain(m.settings_deleteAccount_passwordRequiredHint());
		expect(body.match(/href="#newPassword"/g)).toHaveLength(2);
		expect(body).toContain('id="newPassword"');
		expect(body).toMatch(/href="#newPassword" class="[^"]*min-h-11/);
	});

	it('keeps enabling 2FA available, which needs no password', () => {
		const body = renderPage({ hasPassword: false, twoFactorEnabled: false });

		expect(isDisabled(lastButtonMarkup(body, 'Enable 2FA'))).toBe(false);
		expect(body).not.toContain(TWO_FACTOR_HINT_ID);
	});

	it.each(ACTIONS)('makes %s available once the form reports a password', (label, hintId) => {
		form.setPasswordOnRender = true;
		const body = renderPage({ hasPassword: false });

		expect(isDisabled(lastButtonMarkup(body, label))).toBe(false);
		expect(body).not.toContain(hintId);
	});
});

describe('settings page with a password', () => {
	it.each(ACTIONS)('leaves %s available without a hint', (label, hintId) => {
		const body = renderPage({ hasPassword: true });

		expect(isDisabled(lastButtonMarkup(body, label))).toBe(false);
		expect(body).not.toContain(hintId);
	});
});
