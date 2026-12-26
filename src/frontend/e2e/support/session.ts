import { expect, type Page } from '@playwright/test';
import type { Credentials } from './accounts.ts';

/** A freshly started dev server compiles a page on its first visit, which can take a while. */
const FIRST_VISIT_TIMEOUT = 30_000;

/**
 * Opens a page and waits until it is interactive. SvelteKit adds its route announcer once the page
 * is hydrated; a form submitted before that would post natively instead of calling the API.
 */
export async function openPage(page: Page, url: string): Promise<void> {
	await page.goto(url);
	await expect(page.locator('#svelte-announcer')).toBeAttached({ timeout: FIRST_VISIT_TIMEOUT });
}

/** Submits the login form on the current page. The caller asserts where it leads. */
export async function submitLogin(page: Page, { email, password }: Credentials): Promise<void> {
	await page.getByRole('textbox', { name: 'Email address' }).fill(email);
	await page.getByRole('textbox', { name: 'Password' }).fill(password);
	await page.getByRole('button', { name: 'Sign in', exact: true }).click();
}

/** The user is on the dashboard, inside the signed-in app. */
export async function expectSignedIn(page: Page): Promise<void> {
	await expect(page).toHaveURL(/\/dashboard$/, { timeout: FIRST_VISIT_TIMEOUT });
	await expect(page.getByRole('button', { name: 'Account menu' })).toBeVisible();
}

export async function signIn(page: Page, credentials: Credentials): Promise<void> {
	await openPage(page, '/login');
	await submitLogin(page, credentials);
	await expectSignedIn(page);
}

/**
 * Signs out in the app, which ends every session of the account. Never sign out the shared
 * superuser: tests running in parallel use it too.
 */
export async function signOut(page: Page): Promise<void> {
	await page.getByRole('button', { name: 'Account menu' }).click();
	await page.getByRole('menuitem', { name: 'Logout' }).click();
	await expect(page).toHaveURL(/\/login$/);
}
