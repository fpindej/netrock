import { checkAccessibility } from './support/accessibility.ts';
import { Accounts } from './support/accounts.ts';
import { environment } from './support/environment.ts';
import { openPage, signIn } from './support/session.ts';
import { expect, test } from './support/test.ts';

// First ownership is permanent. Only run on a newly initialized, disposable stack.
// The last owner cannot be deleted while they hold ownership.
if (process.env.E2E_DISPOSABLE_WORKSPACE === '1') {
	test('an operator nominates a first owner without gaining workspace access', async ({
		page: operator,
		browser,
		request
	}) => {
		const owner = await new Accounts(request).create();
		await signIn(operator, environment.superuser);
		await openPage(operator, '/admin/workspaces');
		await expect(operator.getByText('Awaiting owner', { exact: true })).toBeVisible();
		await checkAccessibility(operator, 'workspace directory');
		await operator.getByRole('button', { name: 'Nominate owner' }).click();
		const dialog = operator.getByRole('dialog');
		await dialog.getByLabel('Proposed owner').fill(owner.email);
		await dialog.getByRole('button', { name: 'Find' }).click();
		await dialog.getByRole('button', { name: owner.email }).click();
		await checkAccessibility(operator, 'owner nomination');
		await dialog.getByRole('button', { name: 'Nominate owner' }).click();
		await expect(operator.getByRole('button', { name: 'Withdraw offer' })).toBeVisible();

		const context = await browser.newContext();
		const recipient = await context.newPage();
		try {
			await signIn(recipient, owner);
			await recipient.getByRole('button', { name: 'Review offer' }).click();
			await checkAccessibility(recipient, 'first owner confirmation');
			await recipient.getByRole('button', { name: 'Accept ownership' }).click();
			await recipient.getByRole('link', { name: 'Workspace', exact: true }).click();
			await expect(recipient).toHaveURL(/\/t\/[\da-f-]{36}$/);
			await checkAccessibility(recipient, 'owner overview');
			await recipient.getByRole('link', { name: 'Members', exact: true }).click();
			await expect(
				recipient.getByRole('main').getByText(owner.email, { exact: true }).first()
			).toBeVisible();
			await checkAccessibility(recipient, 'workspace members');

			// A copied owner link must fail even for the operator who created the offer.
			const response = await operator.goto(recipient.url());
			expect([403, 404]).toContain(response?.status());
			await expect(operator.getByText(owner.email)).toHaveCount(0);
			await openPage(operator, '/admin/workspaces');
			await expect(operator.getByRole('button', { name: 'Suspend', exact: true })).toBeVisible();
		} finally {
			await context.close();
		}
	});
}
