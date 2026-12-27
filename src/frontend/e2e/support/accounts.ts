import { randomUUID } from 'node:crypto';
import type { APIRequestContext } from '@playwright/test';
import { environment } from './environment.ts';
import { readJson } from './http.ts';
import { getInvitationLink } from './mailpit.ts';

export interface Credentials {
	email: string;
	password: string;
}

export interface Account extends Credentials {
	id: string;
}

/** Creates accounts for one test through the public API and deletes them afterwards. */
export class Accounts {
	readonly #request: APIRequestContext;
	readonly #emails: string[] = [];
	readonly #roles = new Map<string, string>();
	#authorization: string | undefined;

	constructor(request: APIRequestContext) {
		this.#request = request;
	}

	/** Unique credentials for an account the test creates itself; `cleanUp` deletes it too. */
	newCredentials(): Credentials {
		const id = randomUUID();
		const email = `e2e-${id}@example.com`;
		this.#emails.push(email);
		return { email, password: `E2e-${id}-Aa1` };
	}

	/** Creates an account that has accepted its invitation: it can sign in and hold roles. */
	async create(): Promise<Account> {
		const { email, password } = this.newCredentials();
		const headers = await this.#superuserHeaders();

		const invitation = await this.#request.post('/api/v1/admin/users', {
			headers,
			data: { email }
		});
		const { id } = await readJson<{ id: string }>(invitation, 'invite an account');

		const link = new URL(await getInvitationLink(this.#request, email));
		const reset = await this.#request.post('/api/auth/password/reset', {
			data: { token: link.searchParams.get('token'), newPassword: password }
		});
		await readJson(reset, 'accept the invitation');

		return { id, email, password };
	}

	/** A unique, unprivileged platform role for this account's assignment test. */
	async createRole(account: Account): Promise<string> {
		const name = `Test-${randomUUID()}`;
		const response = await this.#request.post('/api/v1/admin/roles', {
			headers: await this.#superuserHeaders(),
			data: { name }
		});
		const { id } = await readJson<{ id: string }>(response, 'create an empty platform role');
		this.#roles.set(id, account.id);
		return name;
	}

	/** Deletes every account of this test, so repeated runs leave a local database as it was. */
	async cleanUp(): Promise<void> {
		for (const [roleId, userId] of this.#roles) {
			const headers = await this.#superuserHeaders();
			// A failed assertion may leave the role assigned. Remove it before deleting either row.
			const assignment = await this.#request.get(`/api/v1/admin/users/${userId}/role-assignment`, {
				headers
			});
			const { currentRoles } = await readJson<{ currentRoles: { id: string }[] }>(
				assignment,
				'check test roles'
			);
			if (currentRoles.some((role) => role.id === roleId)) {
				const removal = await this.#request.delete(
					`/api/v1/admin/users/${userId}/role-assignments/${roleId}`,
					{ headers }
				);
				await readJson(removal, 'clear a test role assignment');
			}
			const deletion = await this.#request.delete(`/api/v1/admin/roles/${roleId}`, { headers });
			await readJson(deletion, 'delete a test role');
		}
		for (const email of this.#emails) {
			const headers = await this.#superuserHeaders();
			const search = await this.#request.get('/api/v1/admin/users', {
				headers,
				params: { search: email }
			});
			const { items } = await readJson<{ items: Pick<Account, 'id' | 'email'>[] }>(
				search,
				'find the account'
			);

			for (const user of items.filter((item) => item.email === email)) {
				const deletion = await this.#request.delete(`/api/v1/admin/users/${user.id}`, { headers });
				await readJson(deletion, 'delete the account');
			}
		}
	}

	async #superuserHeaders(): Promise<{ authorization: string }> {
		if (!this.#authorization) {
			const { email, password } = environment.superuser;
			const response = await this.#request.post('/api/auth/login', {
				data: { username: email, password }
			});
			const { accessToken } = await readJson<{ accessToken: string }>(
				response,
				'sign in as the superuser'
			);
			this.#authorization = `Bearer ${accessToken}`;
		}
		return { authorization: this.#authorization };
	}
}
