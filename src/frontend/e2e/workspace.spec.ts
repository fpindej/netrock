import type { ConsoleMessage, Locator, Page, Request } from '@playwright/test';
import { checkAccessibility } from './support/accessibility.ts';
import { Accounts } from './support/accounts.ts';
import { environment } from './support/environment.ts';
import { openPage, signIn } from './support/session.ts';
import { expect, test } from './support/test.ts';

// Catch both document requests and SvelteKit data requests before activation.
async function checkIntent(page: Page, link: Locator) {
	const requests: string[] = [];
	const warnings: string[] = [];
	const record = (request: Request) => {
		if (new URL(request.url()).pathname.includes('/t/')) requests.push(request.url());
	};
	const warn = (message: ConsoleMessage) => {
		if (message.text().includes('preload-data')) warnings.push(message.text());
	};
	page.on('request', record);
	page.on('console', warn);
	try {
		await expect(link).toHaveAttribute('data-sveltekit-preload-data', 'false');
		await link.hover();
		await link.dispatchEvent('touchstart', { touches: [] });
		await page.evaluate(
			() =>
				new Promise<void>((done) =>
					requestAnimationFrame(() => requestAnimationFrame(() => done()))
				)
		);
		expect(requests).toEqual([]);
		expect(warnings).toEqual([]);
	} finally {
		page.off('request', record);
		page.off('console', warn);
	}
}

// Hold the real authority request until the new page has painted. A settled-state
// assertion alone misses an empty picker, a remounted shell and a fading heading.
async function checkAccountTransition(page: Page, mobile: boolean) {
	const workspace = page.url();
	const toggle = page.getByRole('main').getByRole('button', { name: 'Toggle sidebar' });
	const shell = await page.locator('[data-slot="sidebar-wrapper"]').elementHandle();
	const header = page.locator(mobile ? 'main > header' : '[data-slot="sidebar-header"]');
	await expect(header).toContainText('Orchard');
	const pending = Promise.withResolvers<void>();
	const pattern = '**/workspace-navigation/*';
	await page.route(
		pattern,
		async (route) => {
			await pending.promise;
			await route.continue();
		},
		{ times: 1 }
	);
	const request = page.waitForRequest(pattern);
	try {
		if (mobile) await toggle.click();
		await page.getByRole('link', { name: 'Profile', exact: true }).click();
		await request;
		if (mobile) await expect(page.getByRole('dialog')).toBeHidden();
		await expect(page).toHaveURL(/\/profile$/);
		await expect(page.locator('main h1')).toBeFocused();
		await shell.evaluate(async (element, mobile) => {
			for (let frame = 0; frame < 5; frame++) {
				await new Promise(requestAnimationFrame);
				const header = element.querySelector(
					mobile ? 'main > header' : '[data-slot="sidebar-header"]'
				);
				if (!element.isConnected || !header?.textContent.includes('Orchard'))
					throw new Error('Workspace header disappeared during revalidation');
				if (!mobile && !element.querySelector('a[href$="?view=members"]'))
					throw new Error('Workspace links disappeared during revalidation');
				for (let node = element.querySelector('main h1'); node; node = node.parentElement) {
					if (getComputedStyle(node).opacity !== '1')
						throw new Error('Page faded during navigation');
				}
			}
		}, mobile);
	} finally {
		pending.resolve();
	}
	const response = await (await request).response();
	expect(response?.status()).toBe(200);
	await expect(header).toContainText('Orchard');
	await expect(page.locator('main h1')).toBeFocused();
	if (mobile) await toggle.click();
	await page.getByRole('link', { name: 'Overview', exact: true }).click();
	await expect(page).toHaveURL(workspace);
	await expect(header).toContainText('Orchard');
	expect(await shell.evaluate((element) => element.isConnected)).toBe(true);
	await shell.dispose();
}

async function readMembershipId(page: Page) {
	const details = page.getByText('Technical details', { exact: true });
	await details.click();
	const id = await page
		.getByText('Your membership ID', { exact: true })
		.locator('..')
		.getByRole('definition')
		.innerText();
	expect(id).toMatch(/^[a-f0-9-]{36}$/);
	await details.click();
	return id;
}

/** Exercise a real mouse drop and the normal keyboard alternative on the same ladder. */
async function arrangeRoles(page: Page) {
	const dialog = page.getByRole('dialog');
	const ladder = page.locator('#workspace-roles');
	for (const role of ['Support', 'Supervisor']) {
		await ladder.getByRole('button', { name: 'Create Role' }).click();
		await dialog.getByRole('textbox').fill(role);
		await dialog.getByRole('checkbox', { name: 'View roles' }).click();
		if (role === 'Supervisor') {
			await dialog.getByRole('checkbox', { name: 'Manage lower-level members' }).click();
			await expect(dialog.getByText(/Move this role above/)).toBeVisible();
		}
		await dialog.getByRole('button', { name: 'Create Role' }).click();
		await expect(ladder.getByRole('heading', { name: role, exact: true })).toBeVisible();
	}
	const supervisor = ladder.getByRole('article', { name: 'Supervisor', exact: true });
	const handle = supervisor.locator('[data-drag-handle]');
	await handle.scrollIntoViewIfNeeded();
	await handle.hover();
	await page.mouse.down();
	const position = await handle.boundingBox();
	if (!position) throw new Error('Role handle missing');
	await page.mouse.move(position.x + 40, position.y + 12, { steps: 5 });
	const gap = ladder.locator('[data-role-drop]').filter({ hasText: 'New level here' }).first();
	await gap.hover();
	const dropped = page.waitForResponse(
		(r) => r.request().method() === 'PUT' && r.url().endsWith('/position')
	);
	await page.mouse.up();
	expect((await dropped).status()).toBe(204);
	// The response precedes the refreshed catalog. A card can also be first in a tie.
	await expect(ladder.getByText('Same level', { exact: true })).toHaveCount(0);
	await expect(ladder.getByRole('article').first()).toHaveAccessibleName('Supervisor');
	await page.setViewportSize({ width: 375, height: 812 });
	const move = ladder.getByRole('button', { name: 'Move role Support' });
	await move.press('Enter');
	await dialog.getByRole('radio', { name: /Join Supervisor/ }).press('Space');
	await dialog.getByRole('button', { name: 'Move', exact: true }).click();
	await expect(ladder.getByText('Same level', { exact: true })).toBeVisible();
	await move.press('Enter');
	await dialog
		.getByRole('radio', { name: /No authority/ })
		.last()
		.press('Space');
	await dialog.getByRole('button', { name: 'Move', exact: true }).click();
	await expect(ladder.getByText('Same level', { exact: true })).toHaveCount(0);
	await page.setViewportSize({ width: 1280, height: 720 });
}

// First ownership is permanent. Only run on a newly initialized, disposable stack.
// The last owner cannot be deleted while they hold ownership.
if (process.env.E2E_DISPOSABLE_WORKSPACE === '1') {
	test('an operator needs a membership to enter and a transfer to manage a workspace', async ({
		page: operator,
		browser,
		accounts,
		request
	}) => {
		const owner = await new Accounts(request).create();
		await signIn(operator, environment.superuser);
		await openPage(operator, '/admin/workspaces');
		const firstWorkspace = operator.getByRole('listitem').filter({
			has: operator.getByRole('heading', { name: 'Workspace', exact: true })
		});
		await expect(firstWorkspace.getByText('Awaiting owner', { exact: true })).toBeVisible();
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
			const multiple = process.env.DatabasePreparation__InitializeMultipleWorkspaces === 'true';
			if (multiple) {
				const first = recipient.getByRole('link', { name: 'Workspace', exact: true });
				await checkIntent(recipient, first);
				await first.press('Enter');
			}
			await expect(recipient).toHaveURL(/\/t\/[\da-f-]{36}$/);
			if (!multiple) {
				const home = recipient.url();
				const shell = await recipient.locator('[data-slot="sidebar-wrapper"]').elementHandle();
				await recipient.getByRole('link', { name: 'Account overview', exact: true }).click();
				await expect(recipient).toHaveURL(/\/dashboard\?account$/);
				await recipient.getByRole('link', { name: 'Overview', exact: true }).click();
				await expect(recipient).toHaveURL(home);
				expect(await shell.evaluate((element) => element.isConnected)).toBe(true);
				await shell.dispose();
			}
			await checkAccessibility(recipient, 'owner overview');
			const membershipId = await readMembershipId(recipient);
			await recipient.setViewportSize({ width: 375, height: 812 });
			// Wait for the responsive controller to mount the drawer before clicking its trigger.
			await expect(recipient.locator('[data-slot="sidebar-inner"]')).toHaveCount(0);
			for (let visit = 0; visit < 2; visit++) {
				await recipient.getByRole('button', { name: 'Toggle sidebar' }).click();
				const drawer = recipient.getByRole('dialog');
				await drawer.getByRole('link', { name: 'Roles', exact: true }).click();
				await expect(drawer).toBeHidden();
				await expect(recipient).toHaveURL(/#workspace-roles$/);
				await expect(recipient.locator('#workspace-roles')).toBeFocused();
			}
			await recipient.setViewportSize({ width: 1280, height: 720 });
			await recipient.getByRole('link', { name: 'Members', exact: true }).click();
			const roster = recipient.getByRole('main');
			const reference = roster.getByText(membershipId, { exact: true });
			await expect(reference).toBeHidden();
			await roster.locator('summary').filter({ hasText: 'Membership ID' }).first().click();
			await expect(reference).toBeVisible();
			await expect(
				roster.getByRole('button', { name: 'Copy full ID · Membership ID' })
			).toBeVisible();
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
			if (!multiple) {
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
			const target = second.getByRole('menuitem', { name: 'Orchard' });
			await checkIntent(second, target);
			await target.click();
			await expect(second.getByRole('heading', { name: 'Orchard' })).toBeVisible();
			const orchard = second.url();
			// A tab remembers only its own enrollment while account pages stay global.
			const other = await context.newPage();
			await openPage(other, orchard);
			await other.emulateMedia({ reducedMotion: 'no-preference' });
			await checkAccountTransition(other, false);
			await other.setViewportSize({ width: 320, height: 800 });
			await expect(other.locator('[data-slot="sidebar-inner"]')).toHaveCount(0);
			await checkAccountTransition(other, true);
			await other.setViewportSize({ width: 1280, height: 720 });
			const overview = other.getByRole('link', { name: 'Overview', exact: true });
			await other.getByRole('link', { name: 'Profile', exact: true }).click();
			await expect(other).toHaveURL(/\/profile$/);
			await expect(overview).toHaveAttribute('href', new URL(orchard).pathname);
			await other.reload();
			await expect(overview).toHaveAttribute('href', new URL(orchard).pathname);
			await other.getByRole('link', { name: 'Account overview', exact: true }).click();
			await expect(other).toHaveURL(/\/dashboard$/);
			await expect(overview).toHaveAttribute('href', new URL(orchard).pathname);
			await other.goBack();
			await expect(other).toHaveURL(/\/profile$/);
			await expect(overview).toHaveAttribute('href', new URL(orchard).pathname);
			await other.goForward();
			await expect(other).toHaveURL(/\/dashboard$/);
			await other.getByRole('link', { name: 'Members', exact: true }).click();
			await expect(other).toHaveURL(orchard + '?view=members');
			await other.getByRole('link', { name: 'Settings', exact: true }).click();
			await expect(other).toHaveURL(/\/settings$/);
			await expect(overview).toHaveAttribute('href', new URL(orchard).pathname);
			await expect(
				recipient.getByRole('link', { name: 'Overview', exact: true })
			).not.toHaveAttribute('href', new URL(orchard).pathname);

			await recipient.getByRole('link', { name: 'Overview', exact: true }).click();
			await recipient.getByLabel('Workspace name').fill('Northwind');
			await recipient.getByRole('button', { name: 'Save name' }).click();
			await expect(recipient.getByRole('heading', { name: 'Northwind' })).toBeVisible();
			await second.reload();
			await expect(second.getByLabel('Workspace name')).toHaveValue('Orchard');
			await second.getByLabel('Workspace name').fill('Stale edit');

			// Suspend just the second workspace while its rename form is still open.
			await openPage(operator, '/admin/workspaces');
			const actions = operator.getByRole('group', { name: 'Orchard', exact: true });
			await actions.getByRole('button', { name: 'Suspend' }).click();
			const confirmation = operator.getByRole('alertdialog');
			await confirmation.getByRole('button', { name: 'Suspend' }).click();
			await expect(actions.getByRole('button', { name: 'Resume' })).toBeVisible();
			await other.bringToFront();
			await other.evaluate(() => window.dispatchEvent(new Event('focus')));
			await expect(overview).toHaveCount(0);
			await expect(other.getByRole('button', { name: 'Account menu' })).toBeVisible();
			await expect(other).toHaveURL(/\/settings$/);
			await other.close();
			await second.getByRole('button', { name: 'Save name' }).click();
			await expect(second.getByLabel('Workspace name')).toHaveCount(0);
			await recipient.reload();
			await expect(recipient.getByLabel('Workspace name')).toHaveValue('Northwind');
			await actions.getByRole('button', { name: 'Resume' }).click();
			await confirmation.getByRole('button', { name: 'Resume' }).click();
			await expect(actions.getByRole('button', { name: 'Suspend' })).toBeVisible();
			await openPage(second, orchard);
			await expect(second.getByLabel('Workspace name')).toHaveValue('Orchard');

			await second.getByText('View my access', { exact: true }).click();
			await expect(second.getByText('Manage lower-level members', { exact: true })).toBeVisible();
			await expect(second.getByText('Use the assistant', { exact: true })).toBeVisible();
			await arrangeRoles(second);

			// Give another account access to Orchard alone. Removing that membership must
			// invalidate its open URL without changing the owner's other workspace.
			const invitee = await accounts.create();
			await second.getByRole('link', { name: 'Members', exact: true }).click();
			await second.getByRole('textbox', { name: 'Email', exact: true }).fill(invitee.email);
			await second.getByRole('button', { name: 'Invite member' }).click();
			await expect(second.getByRole('button', { name: 'Revoke', exact: true })).toBeVisible();

			const guest = await browser.newContext();
			try {
				const member = await guest.newPage();
				await signIn(member, invitee);
				const pending = await guest.request.get(orchard);
				expect([403, 404]).toContain(pending.status());
				const destinations = async () => {
					const result = await guest.request.get(
						new URL('/api/v1/account/workspaces', orchard).href
					);
					expect(result.status()).toBe(200);
					return result.json();
				};
				expect(await destinations()).toEqual([]);
				await member.getByRole('button', { name: 'Review offer' }).click();
				await member.getByRole('button', { name: 'Join workspace' }).click();
				await member.getByRole('link', { name: 'Orchard', exact: true }).click();
				await expect(member).toHaveURL(orchard);
				const localId = await readMembershipId(member);
				expect(await destinations()).toEqual([
					{
						tenantId: new URL(orchard).pathname.split('/').at(-1),
						name: 'Orchard',
						isSingleWorkspace: false
					}
				]);
				await expect(member.getByRole('link', { name: 'Members', exact: true })).toHaveCount(0);
				const foreign = await guest.request.get(recipient.url());
				expect([403, 404]).toContain(foreign.status());
				expect(await foreign.text()).not.toContain('Northwind');

				await openPage(second, second.url());
				await expect(second.getByText(invitee.email, { exact: true })).toHaveCount(0);
				const row = second
					.getByRole('listitem')
					.filter({ has: second.getByText(localId, { exact: true }) });
				await row.getByRole('button', { name: 'Edit roles' }).click();
				const roles = second.getByRole('dialog');
				await roles.getByRole('checkbox', { name: 'Supervisor' }).click();
				await roles.getByRole('button', { name: 'Save roles' }).click();
				await expect(row.getByText('Supervisor', { exact: true })).toBeVisible();
				const delegated = await member.reload();
				expect(delegated?.status()).toBe(200);
				await member.getByRole('link', { name: 'Members', exact: true }).click();
				await expect(member.getByRole('heading', { name: /Members/ }).first()).toBeVisible();
				await expect(member.getByRole('button', { name: 'Invite member' })).toHaveCount(0);
				await expect(member.getByRole('button', { name: 'Edit roles' })).toHaveCount(0);
				await expect(member.getByText('You cannot change your own membership.')).toBeVisible();
				await openPage(member, orchard);
				await second
					.getByRole('listitem')
					.filter({ has: second.getByText(localId, { exact: true }) })
					.getByRole('button', { name: /^Actions for / })
					.click();
				await second.getByRole('menuitem', { name: 'Remove', exact: true }).click();
				const removal = second.getByRole('dialog');
				await expect(removal).toContainText(localId);
				await removal.getByRole('button', { name: 'Remove', exact: true }).click();
				await expect(second.getByText(localId, { exact: true })).toHaveCount(0);
				const revoked = await member.reload();
				expect([403, 404]).toContain(revoked?.status());
				await expect(member.getByText(localId)).toHaveCount(0);
				expect(await destinations()).toEqual([]);
				await recipient.reload();
				await expect(recipient.getByLabel('Workspace name')).toHaveValue('Northwind');
			} finally {
				await guest.close();
			}

			// A platform operator enters through the same invitation flow. An independent
			// ownership transfer changes who can administer Orchard alone.
			const open = operator.getByRole('link', { name: 'Open workspace' });
			await expect(open).toHaveCount(0);
			await second
				.getByRole('textbox', { name: 'Email', exact: true })
				.fill(environment.superuser.email);
			await second.getByRole('button', { name: 'Invite member' }).click();
			await expect(second.getByRole('button', { name: 'Revoke', exact: true })).toBeVisible();
			await openPage(operator, '/dashboard');
			await operator.getByRole('button', { name: 'Review offer' }).click();
			await operator.getByRole('button', { name: 'Join workspace' }).click();
			await expect(operator.getByRole('link', { name: 'Orchard', exact: true })).toBeVisible();
			await openPage(operator, '/admin/workspaces');
			await expect(open).toHaveCount(1);
			await checkIntent(operator, open);
			await open.click();
			await expect(operator).toHaveURL(orchard);
			const operatorId = await readMembershipId(operator);
			const members = operator.getByRole('link', { name: 'Members', exact: true });
			await expect(members).toHaveCount(0);
			await openPage(second, second.url());
			await second
				.getByRole('listitem')
				.filter({ has: second.getByText(operatorId, { exact: true }) })
				.getByRole('button', { name: /^Actions for / })
				.click();
			await second.getByRole('menuitem', { name: 'Offer ownership' }).click();
			await second.getByRole('dialog').getByRole('button', { name: 'Offer ownership' }).click();
			await expect(second.getByRole('button', { name: 'Withdraw offer' })).toBeVisible();
			await openPage(operator, '/dashboard');
			await operator.getByRole('button', { name: 'Review offer' }).click();
			await operator.getByRole('button', { name: 'Accept ownership' }).click();
			await expect(operator.getByRole('button', { name: 'Review offer' })).toHaveCount(0);
			await openPage(operator, orchard);
			await members.click();
			await expect(operator.getByRole('button', { name: 'Invite member' })).toBeVisible();
			await second.bringToFront();
			await second.evaluate(() => window.dispatchEvent(new Event('focus')));
			await expect(second.getByRole('link', { name: 'Members', exact: true })).toHaveCount(0);
			await expect(second.getByText('No role permissions.', { exact: false })).toBeVisible();
			await second.reload();
			await expect(second.getByRole('link', { name: 'Overview', exact: true })).toHaveAttribute(
				'aria-current',
				'page'
			);
			const north = recipient.url();
			await recipient.reload();
			await recipient.getByRole('link', { name: 'Members', exact: true }).click();
			await expect(recipient).toHaveURL(north + '?view=members');
			await recipient.goBack();
			await expect(recipient).toHaveURL(north);
			await recipient.goForward();
			await expect(recipient.getByRole('link', { name: 'Members', exact: true })).toHaveAttribute(
				'aria-current',
				'page'
			);
			await second.getByRole('button', { name: /Choose a workspace.*Orchard/ }).click();
			await second.getByRole('menuitem', { name: 'Northwind' }).click();
			await expect(second).toHaveURL(north);
			// A workspace switch loads a new document. Wait for the picker to hydrate.
			await expect(second.locator('#svelte-announcer')).toBeAttached();
			await expect(second.getByRole('link', { name: 'Members', exact: true })).toBeVisible();
			await second.getByRole('button', { name: /Choose a workspace.*Northwind/ }).click();
			await second.getByRole('menuitem', { name: 'Orchard' }).click();
			await expect(second).toHaveURL(orchard);
			await expect(second.getByRole('link', { name: 'Members', exact: true })).toHaveCount(0);
			await expect(recipient).toHaveURL(north + '?view=members');
			await recipient.getByRole('link', { name: 'Overview', exact: true }).click();
			await expect(recipient).toHaveURL(north);
			const otherWorkspace = await operator.goto(recipient.url());
			expect([403, 404]).toContain(otherWorkspace?.status());
			await expect(operator.getByText(membershipId)).toHaveCount(0);
			await recipient.reload();
			await expect(recipient.getByLabel('Workspace name')).toHaveValue('Northwind');
		} finally {
			await context.close();
		}
	});
}
