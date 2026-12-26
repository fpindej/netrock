import { checkAccessibility } from './support/accessibility.ts';
import { openPage } from './support/session.ts';
import { expect, test } from './support/test.ts';

test('registration keeps the required fields visible on a narrow phone', async ({ page }) => {
	await page.setViewportSize({ width: 320, height: 720 });
	await openPage(page, '/register');
	await expect(page.getByLabel('Email', { exact: true })).toBeVisible();
	await expect(page.locator('input[autocomplete="new-password"]')).toHaveCount(2);
	for (const field of await page.locator('input[autocomplete="new-password"]').all())
		await expect(field).toBeVisible();
	const first = page.getByLabel('First name');
	await expect(first).toBeHidden();
	const optional = page.getByText('Name and phone (optional)');
	await optional.focus();
	await page.keyboard.press('Enter');
	await expect(first).toBeVisible();
	await expect(page.getByLabel('Phone number')).toBeVisible();
	await checkAccessibility(page, 'registration');
	expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(320);
});

test('a missing reset token offers a fresh link on short screens', async ({ page }) => {
	await page.setViewportSize({ width: 667, height: 320 });
	await openPage(page, '/reset-password');
	await checkAccessibility(page, 'invalid reset link');
	await page.getByRole('link', { name: 'Request a new link' }).click();
	await expect(page).toHaveURL(/\/forgot-password$/);
	await expect(page.getByRole('button', { name: 'Send reset link' })).toBeVisible();
	await checkAccessibility(page, 'forgot password');
});
