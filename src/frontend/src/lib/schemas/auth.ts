import { z } from 'zod';
import * as m from '#lib/paraglide/messages';

const PASSWORD_MIN_LENGTH = 6;
const PASSWORD_MAX_LENGTH = 255;

/** Mirrors the backend new-password validators, which accept only ASCII letters and digits per class. */
export const passwordRules = [
	{
		label: () =>
			m.auth_passwordRequirements_length({ min: PASSWORD_MIN_LENGTH, max: PASSWORD_MAX_LENGTH }),
		test: (password: string) =>
			password.length >= PASSWORD_MIN_LENGTH && password.length <= PASSWORD_MAX_LENGTH
	},
	{
		label: () => m.auth_passwordRequirements_lowercase(),
		test: (password: string) => /[a-z]/.test(password)
	},
	{
		label: () => m.auth_passwordRequirements_uppercase(),
		test: (password: string) => /[A-Z]/.test(password)
	},
	{
		label: () => m.auth_passwordRequirements_digit(),
		test: (password: string) => /[0-9]/.test(password)
	}
];

export const newPasswordSchema = z
	.string()
	.refine((password) => passwordRules.every((rule) => rule.test(password)), {
		error: () => m.auth_passwordRequirements_unmet()
	});

export function localizePasswordErrors(errors: Record<string, string>): Record<string, string> {
	const localized = { ...errors };
	if ('password' in errors) localized.password = m.auth_passwordRequirements_unmet();
	if ('newPassword' in errors) localized.newPassword = m.auth_passwordRequirements_unmet();
	if ('currentPassword' in errors)
		localized.currentPassword = m.settings_changePassword_checkCurrent();
	return localized;
}

export const loginSchema = z.object({
	email: z.string().email(),
	password: z.string().min(1),
	rememberMe: z.boolean().default(false)
});

export const registerSchema = z
	.object({
		email: z.string().email(),
		password: newPasswordSchema,
		confirmPassword: z.string(),
		firstName: z.string().default(''),
		lastName: z.string().default(''),
		phoneNumber: z.string().default('')
	})
	.refine((d) => d.password === d.confirmPassword, {
		error: () => m.auth_resetPassword_mismatch(),
		path: ['confirmPassword']
	});
