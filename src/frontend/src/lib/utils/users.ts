import type { AdminUser } from '#lib/types';

/** The user's name, else the username (the email, already masked for callers without PII access). */
export function getUserDisplayName(
	user: Pick<AdminUser, 'firstName' | 'lastName' | 'username'>
): string {
	return [user.firstName, user.lastName].filter(Boolean).join(' ').trim() || user.username;
}
