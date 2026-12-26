import { checkAccessibility } from './support/accessibility.ts';
import { expectSignedIn, openPage, signIn, signOut, submitLogin } from './support/session.ts';
import { expect, test } from './support/test.ts';
import { generateTotp } from './support/totp.ts';

test('a user turns on two-factor authentication and signs in with a code', async ({
	page,
	accounts
}) => {
	const account = await accounts.create();
	await signIn(page, account);

	await openPage(page, '/settings');
	await checkAccessibility(page, 'settings');

	await page.getByRole('button', { name: 'Enable 2FA' }).click();
	const dialog = page.getByRole('dialog');
	const sharedKey = await dialog.getByRole('code').innerText();
	await checkAccessibility(page, 'two-factor setup');

	// The sixth digit submits the code.
	await dialog.getByRole('textbox', { name: /6-digit code/ }).fill(generateTotp(sharedKey));
	await expect(dialog.getByRole('list', { name: 'Recovery codes' })).toBeVisible();
	await checkAccessibility(page, 'recovery codes');
	await dialog.getByRole('checkbox', { name: 'I have saved these codes' }).check();
	await dialog.getByRole('button', { name: 'Done' }).click();
	await expect(dialog).toBeHidden();

	await signOut(page);
	await submitLogin(page, account);
	const code = page.getByRole('textbox', { name: 'Authentication code' });
	await expect(code).toBeVisible();
	await checkAccessibility(page, 'two-factor sign-in');

	await code.fill(generateTotp(sharedKey));
	await expectSignedIn(page);
});
