import { checkAccessibility } from './support/accessibility.ts';
import { environment } from './support/environment.ts';
import { openPage, signIn } from './support/session.ts';
import { expect, test } from './support/test.ts';

test('an administrator assigns a role to a user and removes it again', async ({
	page,
	accounts
}) => {
	const account = await accounts.create();
	const role = await accounts.createRole(account);
	await signIn(page, environment.superuser);
	await openPage(page, `/admin/users/${account.id}`);
	await checkAccessibility(page, 'user detail');

	const currentRoles = page.getByRole('list', { name: 'Current Roles' });
	const removeRole = currentRoles.getByRole('button', { name: `Remove ${role}`, exact: true });
	await expect(currentRoles).toBeHidden();

	await page.getByLabel('Assign Role').click();
	await expect(page.getByRole('option', { name: /^Admin\b/ })).toHaveCount(0);
	await page.getByRole('option', { name: new RegExp(`^${role}\\b`) }).click();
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
