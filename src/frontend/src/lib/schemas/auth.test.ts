import { afterEach, describe, expect, it } from 'vitest';
import * as m from '#lib/paraglide/messages';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { localizePasswordErrors, loginSchema, newPasswordSchema, registerSchema } from './auth';

const registration = { email: 'test@example.com' };

describe('newPasswordSchema', () => {
	it.each([
		['6 characters', 'Abcde1'],
		['255 characters', 'Aa1'.padEnd(255, 'x')],
		['symbols and spaces', 'Ab 1-!']
	])('accepts %s', (_, password) => {
		expect(newPasswordSchema.safeParse(password).success).toBe(true);
	});

	it.each([
		['empty', ''],
		['5 characters', 'Abcd1'],
		['256 characters', 'Aa1'.padEnd(256, 'x')],
		['no lowercase letter', 'ABCDE1'],
		['no uppercase letter', 'abcde1'],
		['no digit', 'Abcdef'],
		['only a non-ASCII lowercase letter', 'ABCDé1'],
		['only a non-ASCII uppercase letter', 'Ébcde1'],
		['only a non-ASCII digit', 'Abcde\u0661']
	])('rejects %s with a localized message', (_, password) => {
		const issues = newPasswordSchema.safeParse(password).error?.issues;

		expect(issues?.map((issue) => issue.message)).toEqual([m.auth_passwordRequirements_unmet()]);
	});
});

describe('registerSchema', () => {
	it('accepts a matching password that meets the policy', () => {
		const data = { ...registration, password: 'Abcde1', confirmPassword: 'Abcde1' };

		expect(registerSchema.safeParse(data).success).toBe(true);
	});

	it('reports a policy violation on the password field only', () => {
		const data = { ...registration, password: 'abc', confirmPassword: 'abc' };
		const issues = registerSchema.safeParse(data).error?.issues;

		expect(issues?.map((issue) => issue.path)).toEqual([['password']]);
	});

	it('reports a mismatch on the confirmation field', () => {
		const data = { ...registration, password: 'Abcde1', confirmPassword: 'Abcde2' };
		const issues = registerSchema.safeParse(data).error?.issues;

		expect(issues?.map(({ path, message }) => ({ path, message }))).toEqual([
			{ path: ['confirmPassword'], message: m.auth_resetPassword_mismatch() }
		]);
	});
});

describe('loginSchema', () => {
	it('does not apply the new-password policy', () => {
		expect(loginSchema.safeParse({ ...registration, password: 'x' }).success).toBe(true);
	});
});

describe('localizePasswordErrors', () => {
	const originalLocale = getLocale;
	afterEach(() => overwriteGetLocale(originalLocale));

	it.each(['en', 'cs'] as const)('uses %s for password fields only', (locale) => {
		overwriteGetLocale(() => locale);
		const errors = { password: 'raw', newPassword: 'raw', currentPassword: 'raw', email: 'other' };
		const policy = m.auth_passwordRequirements_unmet({}, { locale });

		expect(localizePasswordErrors(errors)).toEqual({
			password: policy,
			newPassword: policy,
			currentPassword: m.settings_changePassword_checkCurrent({}, { locale }),
			email: 'other'
		});
		expect(localizePasswordErrors({ email: 'other' })).toEqual({ email: 'other' });
	});
});
