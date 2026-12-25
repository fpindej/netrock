import { getErrorCode, handleMutationError, type MutationErrorOptions } from '#lib/api';

export type ResetPasswordOutcome =
	'success' | 'invalidLink' | 'passwordPolicy' | 'retryable' | 'handled';

const INVALID_LINK_CODES: readonly (string | null)[] = [
	'auth_reset_password_failed',
	'auth_reset_password_token_invalid'
];

interface ResetPasswordOptions extends Pick<MutationErrorOptions, 'cooldown' | 'fallback'> {
	onValidationError: (errors: Record<string, string>) => void;
}

/** Sends a password reset and tells a dead link apart from failures the user can retry. */
export async function runResetPassword(
	request: () => Promise<{ response: Response; error?: unknown }>,
	{ onValidationError, ...options }: ResetPasswordOptions
): Promise<ResetPasswordOutcome> {
	try {
		const { response, error } = await request();
		if (response.ok) return 'success';
		if (response.status >= 500) return 'retryable';

		const code = getErrorCode(error);
		if (INVALID_LINK_CODES.includes(code)) return 'invalidLink';
		if (code === 'auth_password_policy_violation') return 'passwordPolicy';

		let outcome: ResetPasswordOutcome = 'handled';
		handleMutationError(response, error, {
			...options,
			onValidationError(errors) {
				if ('token' in errors) {
					outcome = 'invalidLink';
				} else if ('newPassword' in errors) {
					onValidationError(errors);
				} else {
					outcome = 'retryable';
				}
			},
			onError() {
				outcome = 'retryable';
			}
		});
		return outcome;
	} catch {
		return 'retryable';
	}
}
