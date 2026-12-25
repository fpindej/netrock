import { beforeEach, describe, expect, it, vi } from 'vitest';
import { toast } from '#lib/components/ui/sonner';
import { runResetPassword } from './reset-password';

const cooldown = { start: vi.fn() };
const onValidationError = vi.fn();

const run = (request: Parameters<typeof runResetPassword>[0]) =>
	runResetPassword(request, { cooldown, fallback: 'Failed', onValidationError });

const respond = (status: number, error?: unknown, headers?: HeadersInit) => () =>
	Promise.resolve({ response: new Response(null, { status, headers }), error });

beforeEach(() => {
	cooldown.start.mockReset();
	onValidationError.mockReset();
	vi.spyOn(toast, 'error').mockReturnValue('');
});

describe('runResetPassword', () => {
	it('reports success', async () => {
		await expect(run(respond(204))).resolves.toBe('success');
	});

	it.each(['auth_reset_password_failed', 'auth_reset_password_token_invalid'])(
		'treats %s as an invalid link',
		async (code) => {
			await expect(run(respond(400, { code }))).resolves.toBe('invalidLink');
		}
	);

	it('treats a rejected token field as an invalid link', async () => {
		const error = { code: 'validation_failed', errors: { Token: ['Required'] } };

		await expect(run(respond(400, error))).resolves.toBe('invalidLink');
		expect(onValidationError).not.toHaveBeenCalled();
	});

	it.each([
		['a thrown network error', () => Promise.reject(new TypeError('Failed to fetch'))],
		['a 500', respond(500, { code: 'internal_error', detail: 'Boom' })],
		['a 502', respond(502, { title: 'Bad Gateway' })],
		['a 503', respond(503, { title: 'Service Unavailable' })],
		['a 504 without a body', respond(504)],
		['an unknown 400', respond(400, { code: 'something_else' })],
		['a validation error on no visible field', respond(400, { errors: { $: ['Invalid JSON'] } })]
	])('keeps %s retryable', async (_case, request) => {
		await expect(run(request)).resolves.toBe('retryable');
		expect(toast.error).not.toHaveBeenCalled();
	});

	it('reports a password policy violation separately from an invalid link', async () => {
		await expect(run(respond(400, { code: 'auth_password_policy_violation' }))).resolves.toBe(
			'passwordPolicy'
		);
	});

	it('passes password validation errors to the form', async () => {
		const error = { code: 'validation_failed', errors: { NewPassword: ['Too short'] } };

		await expect(run(respond(400, error))).resolves.toBe('handled');
		expect(onValidationError).toHaveBeenCalledExactlyOnceWith({ newPassword: 'Too short' });
	});

	it('starts the cooldown on a rate limit', async () => {
		await expect(run(respond(429, undefined, { 'Retry-After': '30' }))).resolves.toBe('handled');
		expect(cooldown.start).toHaveBeenCalledExactlyOnceWith(30);
		expect(toast.error).toHaveBeenCalledOnce();
	});
});
