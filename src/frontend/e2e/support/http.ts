import { expect, type APIResponse } from '@playwright/test';

/**
 * Asserts a successful response and returns its JSON body, if it has one. Unlike `toBeOK()`, a
 * failure does not print the request headers, which carry the superuser's token.
 */
export async function readJson<T>(response: APIResponse, action: string): Promise<T> {
	const body = await response.text();
	expect(response.ok(), `${action}: ${response.status()} ${response.ok() ? '' : body}`).toBe(true);
	return (body ? JSON.parse(body) : undefined) as T;
}
