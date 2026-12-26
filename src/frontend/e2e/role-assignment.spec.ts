import { checkAccessibility } from './support/accessibility.ts';
import { environment } from './support/environment.ts';
import { openPage, signIn } from './support/session.ts';
import { expect, test } from './support/test.ts';

const ROLE = 'Admin';

test('an administrator assigns a role to a user and removes it again', async ({
	page,
	accounts
}) => {
	const account = await accounts.create();
	await signIn(page, environment.superuser);
	await openPage(page, `/admin/users/${account.id}`);
	await checkAccessibility(page, 'user detail');

	const currentRoles = page.getByRole('list', { name: 'Current Roles' });
	const removeRole = currentRoles.getByRole('button', { name: `Remove ${ROLE}`, exact: true });
	await expect(removeRole).toBeHidden();

	await page.getByLabel('Assign Role').click();
	await page.getByRole('option', { name: new RegExp(`^${ROLE}\\b`) }).click();
	await page.getByRole('button', { name: 'Assign Role', exact: true }).click();
	await expect(removeRole).toBeVisible();

	// Reloaded, so the assertion reads what the API stored.
	await openPage(page, page.url());
	await removeRole.click();
	await expect(removeRole).toBeHidden();

	await openPage(page, page.url());
	await expect(page.getByLabel('Assign Role')).toBeVisible();
	await expect(removeRole).toBeHidden();
});
