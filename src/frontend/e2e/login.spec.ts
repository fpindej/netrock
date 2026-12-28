import { checkAccessibility } from './support/accessibility.ts';
import { environment } from './support/environment.ts';
import { expectSignedIn, openPage, submitLogin } from './support/session.ts';
import { expect, test } from './support/test.ts';

test('the seeded superuser signs in and lands on the dashboard', async ({ page }) => {
	await openPage(page, '/login');
	await checkAccessibility(page, 'login');

	const login = page.waitForResponse('**/api/auth/login');
	await submitLogin(page, environment.superuser);
	const { accessToken, refreshToken } = await (await login).json();
	// Assert on booleans so a regression cannot write credentials to test reports.
	expect(accessToken === '' && refreshToken === '').toBe(true);

	await expectSignedIn(page);
	await expect(page).toHaveURL(/\/dashboard$/);
	await checkAccessibility(page, 'dashboard');

	const cookies = await page.context().cookies();
	for (const name of ['__Secure-ACCESS-TOKEN', '__Secure-REFRESH-TOKEN']) {
		const cookie = cookies.find((entry) => entry.name === name);
		expect(cookie?.httpOnly && cookie.secure && !!cookie.value).toBe(true);
	}

	const renewed = await page.evaluate(async () => {
		const response = await fetch('/api/auth/refresh', { method: 'POST' });
		const body = await response.json();
		return response.ok && body.accessToken === '' && body.refreshToken === '';
	});
	expect(renewed).toBe(true);
	await page.reload();
	await expectSignedIn(page);
});
