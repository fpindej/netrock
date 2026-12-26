import { checkAccessibility } from './support/accessibility.ts';
import { environment } from './support/environment.ts';
import { getInvitationLink } from './support/mailpit.ts';
import { expectSignedIn, openPage, signIn, submitLogin } from './support/session.ts';
import { expect, test } from './support/test.ts';

test('an invited user sets a password from the email and signs in', async ({
	page: adminPage,
	browser,
	request,
	accounts
}) => {
	const invited = accounts.newCredentials();
	await signIn(adminPage, environment.superuser);
	await openPage(adminPage, '/admin/users');
	await checkAccessibility(adminPage, 'users');

	await adminPage.getByRole('button', { name: 'Invite User' }).click();
	const dialog = adminPage.getByRole('dialog', { name: 'Invite User' });
	await dialog.getByRole('textbox', { name: 'Email' }).fill(invited.email);
	await checkAccessibility(adminPage, 'invite dialog');
	await dialog.getByRole('button', { name: 'Invite User' }).click();
	await expect(dialog).toBeHidden();

	const link = await getInvitationLink(request, invited.email);
	expect(new URL(link).searchParams.has('invited')).toBe(true);

	// The invited person's own browser. Signing the superuser out instead would end every session of
	// that account, including those of the tests running in parallel.
	const context = await browser.newContext();
	const page = await context.newPage();
	await openPage(page, link);
	await checkAccessibility(page, 'set password');

	await page.getByRole('textbox', { name: 'New password', exact: true }).fill(invited.password);
	await page.getByRole('textbox', { name: 'Confirm new password' }).fill(invited.password);
	await page.getByRole('button', { name: 'Set password' }).click();
	await expect(page.getByRole('heading', { name: 'Password set' })).toBeVisible();
	await checkAccessibility(page, 'password set');

	await page.getByRole('link', { name: 'Sign in' }).click();
	await expect(page).toHaveURL(/\/login$/);
	await submitLogin(page, invited);
	await expectSignedIn(page);
	await context.close();
});
