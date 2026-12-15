import { createFormDraft } from '#lib/utils/index.ts';

/**
 * The registration form's draft: first and last name only, never email, phone or password.
 * Shared so the root layout can purge an expired draft at app start, not only when /register
 * is opened again. The draft is scoped to the tab session, but browser tab restore can bring
 * it back, so the 30-minute TTL is what limits it.
 */
export const registerFormDraft = createFormDraft({
	key: 'register-form-draft',
	ttlMs: 30 * 60 * 1000,
	fields: ['firstName', 'lastName']
});
