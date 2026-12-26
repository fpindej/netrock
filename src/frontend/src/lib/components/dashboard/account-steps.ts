import type { User } from '#lib/types';

/** A recommended account setup step, derived from the signed-in user. */
export type AccountStepKey = 'email' | 'twoFactor' | 'password' | 'profile';

/** One account setup step and whether the user has completed it. */
export interface AccountStep {
	key: AccountStepKey;
	done: boolean;
}

/**
 * The recommended account steps in priority order: security steps first, then the profile.
 * Pending steps come before completed ones, so the first entry is the next useful action.
 */
export function getAccountSteps(user: User): AccountStep[] {
	const steps: AccountStep[] = [
		{ key: 'email', done: user.emailConfirmed },
		{ key: 'twoFactor', done: user.twoFactorEnabled },
		// A password is the fallback when a linked provider is unavailable
		{ key: 'password', done: user.hasPassword },
		{ key: 'profile', done: !!(user.firstName && user.lastName) }
	];
	return [...steps.filter((step) => !step.done), ...steps.filter((step) => step.done)];
}

/** How many of the recommended steps the user has completed, and how many there are. */
export function getAccountReadiness(user: User): { done: number; total: number } {
	const steps = getAccountSteps(user);
	return { done: steps.filter((step) => step.done).length, total: steps.length };
}
