import { readFile } from 'node:fs/promises';
import { environment } from './support/environment.ts';
import { signIn } from './support/session.ts';
import { expect, test } from './support/test.ts';

if (process.env.E2E_DISPOSABLE_WORKSPACE === '1') {
	test('only the account owner can retrieve a stored avatar', async ({
		accounts,
		page,
		browser
	}) => {
		const owner = await accounts.create();
		await signIn(page, owner);
		const path = `/api/users/${owner.id}/avatar`;
		const headers = { origin: new URL(environment.baseUrl).origin };
		const upload = await page.request.put('/api/users/me/avatar', {
			headers,
			multipart: {
				file: {
					name: 'icon.png',
					mimeType: 'image/png',
					buffer: await readFile(new URL('../static/favicon-32x32.png', import.meta.url))
				}
			}
		});
		expect(upload.status()).toBe(200);
		const image = await page.request.get(path);
		expect(image.status()).toBe(200);
		expect(image.headers()['content-type']).toBe('image/webp');
		expect(image.headers()['cache-control']).toContain('no-store');

		const operator = await browser.newContext();
		try {
			await signIn(await operator.newPage(), environment.superuser);
			const denied = await operator.request.get(path);
			expect(denied.status()).toBe(404);
			expect((await denied.json()).code).toBe('avatar_not_found');
		} finally {
			await operator.close();
		}
		expect((await page.request.get(path)).status()).toBe(200);
		expect((await page.request.delete('/api/users/me/avatar', { headers })).status()).toBe(200);
		expect((await page.request.get(path)).status()).toBe(404);
	});
}
