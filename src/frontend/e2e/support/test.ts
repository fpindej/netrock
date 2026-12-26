import { test as base } from '@playwright/test';
import { Accounts } from './accounts.ts';

interface Fixtures {
	/** Accounts that belong to this test only. */
	accounts: Accounts;
}

export const test = base.extend<Fixtures>({
	accounts: async ({ request }, use) => {
		const accounts = new Accounts(request);
		await use(accounts);
		await accounts.cleanUp();
	}
});

export { expect } from '@playwright/test';
