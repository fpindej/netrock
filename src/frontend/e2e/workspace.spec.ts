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
			const membershipId = await recipient
				.getByText('Your membership ID', { exact: true })
				.locator('..')
				.getByRole('definition')
				.innerText();
			expect(membershipId).toMatch(/^[a-f0-9-]{36}$/);
			await recipient.getByRole('link', { name: 'Members', exact: true }).click();
			const roster = recipient.getByRole('main');
			await expect(roster.getByText(membershipId, { exact: true })).toBeVisible();
			await expect(roster.getByText('e***@e***.com', { exact: true }).first()).toBeVisible();
			await expect(roster.getByText(owner.email, { exact: true })).toHaveCount(0);
			await checkAccessibility(recipient, 'workspace members');

			// A copied owner link must fail even for the operator who created the offer.
			const response = await operator.goto(recipient.url());
			expect([403, 404]).toContain(response?.status());
			await expect(operator.getByText(owner.email)).toHaveCount(0);
			await expect(operator.getByText(membershipId)).toHaveCount(0);
			await openPage(operator, '/admin/workspaces');
			await expect(operator.getByRole('button', { name: 'Suspend', exact: true })).toBeVisible();
			const create = operator.getByRole('button', { name: 'Create workspace' });
			if (process.env.DatabasePreparation__InitializeMultipleWorkspaces !== 'true') {
				await expect(create).toHaveCount(0);
				return;
			}

			// Give the same account a second membership. Both tabs share a session.
			await create.click();
			await dialog.getByLabel('Workspace name').fill('Orchard');
			await dialog.getByLabel('Proposed owner').fill(owner.email);
			await dialog.getByRole('button', { name: 'Find' }).click();
			await dialog.getByRole('button', { name: owner.email }).click();
			await dialog.getByRole('button', { name: 'Create workspace' }).click();
			await expect(operator.getByRole('button', { name: 'Withdraw offer' })).toBeVisible();
			const second = await context.newPage();
			await openPage(second, '/dashboard');
			await second.getByRole('button', { name: 'Review offer' }).click();
			await second.getByRole('button', { name: 'Accept ownership' }).click();
			await second.getByRole('button', { name: 'Workspaces', exact: true }).click();
			await second.getByRole('menuitem', { name: 'Orchard' }).click();
			await expect(second.getByRole('heading', { name: 'Orchard' })).toBeVisible();
			const orchard = second.url();
			await recipient.getByRole('link', { name: 'Overview', exact: true }).click();
			await recipient.getByLabel('Workspace name').fill('Northwind');
			await recipient.getByRole('button', { name: 'Save name' }).click();
			await expect(recipient.getByRole('heading', { name: 'Northwind' })).toBeVisible();
			await second.reload();
			await expect(second.getByLabel('Workspace name')).toHaveValue('Orchard');
			await second.getByLabel('Workspace name').fill('Stale edit');

			// Suspend just the second workspace while its rename form is still open.
			await openPage(operator, '/admin/workspaces');
			const actions = operator.getByRole('group', { name: /^Orchard ·/ });
			await actions.getByRole('button', { name: 'Suspend' }).click();
			const confirmation = operator.getByRole('alertdialog');
			await confirmation.getByRole('button', { name: 'Suspend' }).click();
			await expect(actions.getByRole('button', { name: 'Resume' })).toBeVisible();
			await second.getByRole('button', { name: 'Save name' }).click();
			await expect(second.getByLabel('Workspace name')).toHaveCount(0);
			await recipient.reload();
			await expect(recipient.getByLabel('Workspace name')).toHaveValue('Northwind');
			await actions.getByRole('button', { name: 'Resume' }).click();
			await confirmation.getByRole('button', { name: 'Resume' }).click();
			await expect(actions.getByRole('button', { name: 'Suspend' })).toBeVisible();
			await openPage(second, orchard);
			await expect(second.getByLabel('Workspace name')).toHaveValue('Orchard');
		} finally {
			await context.close();
		}
	});
}
