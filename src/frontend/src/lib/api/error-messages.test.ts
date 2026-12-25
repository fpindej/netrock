import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';
import * as m from '#lib/paraglide/messages';
import { defaultErrorMessages } from './error-messages';

const BACKEND_SOURCE = readFileSync(
	new URL('../../../../backend/MyProject.Shared/ErrorMessages.cs', import.meta.url),
	'utf8'
);
const BACKEND_CODES = [
	...BACKEND_SOURCE.matchAll(/public static readonly Error \w+\s*=\s*new\(\s*"(\w+)"/g)
]
	.map((match) => match[1])
	.filter((code): code is string => code !== undefined);

/** Codes `ProblemFactory.EnsureCode` assigns to responses the framework generates. */
const FRAMEWORK_CODES = [
	'validation_failed',
	'bad_request',
	'unauthorized',
	'forbidden',
	'not_found',
	'method_not_allowed',
	'payload_too_large',
	'unsupported_media_type',
	'internal_server_error'
];

type LocalizedMessage = (inputs: object, options: { locale: 'en' | 'cs' }) => string;

describe('defaultErrorMessages', () => {
	it('parses the backend error codes', () => {
		// Guards the parser: a missed declaration would make the coverage check pass vacuously
		const declarations = BACKEND_SOURCE.match(/static readonly Error /g);
		expect(BACKEND_CODES.length).toBeGreaterThan(0);
		expect(BACKEND_CODES).toHaveLength(declarations?.length ?? 0);
	});

	it('maps exactly the backend and framework codes', () => {
		expect(Object.keys(defaultErrorMessages).sort()).toEqual(
			[...BACKEND_CODES, ...FRAMEWORK_CODES].sort()
		);
	});

	it.each(Object.entries(defaultErrorMessages))('translates %s to Czech', (_code, message) => {
		const localized = message as LocalizedMessage;
		const en = localized({}, { locale: 'en' });
		const cs = localized({}, { locale: 'cs' });

		expect(en).not.toBe('');
		expect(cs).not.toBe('');
		// A key missing from the cs file falls back to the English text
		expect(cs).not.toBe(en);
	});

	it('keeps deliberately vague errors vague', () => {
		expect(m.auth_error_registrationInvalid({}, { locale: 'en' })).toBe(
			'Registration failed. Please check the provided details.'
		);
		expect(defaultErrorMessages.auth_registration_invalid).toBe(m.auth_error_registrationInvalid);
		expect(defaultErrorMessages.auth_reset_password_failed).toBe(
			defaultErrorMessages.auth_reset_password_token_invalid
		);
		expect(defaultErrorMessages.auth_token_user_not_found).toBe(
			defaultErrorMessages.auth_token_expired
		);
	});
});
