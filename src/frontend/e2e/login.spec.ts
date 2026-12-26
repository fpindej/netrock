import { checkAccessibility } from './support/accessibility.ts';
import { environment } from './support/environment.ts';
import { expectSignedIn, openPage, submitLogin } from './support/session.ts';
import { test } from './support/test.ts';

test('the seeded superuser signs in and lands on the dashboard', async ({ page }) => {
	await openPage(page, '/login');
	await checkAccessibility(page, 'login');

	await submitLogin(page, environment.superuser);

	await expectSignedIn(page);
	await checkAccessibility(page, 'dashboard');
});
