import { afterEach, describe, expect, it, vi } from 'vitest';

async function config(value?: string) {
	vi.doMock('$app/env/private', () => ({
		API_URL: value,
		TURNSTILE_SITE_KEY: '',
		PUBLIC_TURNSTILE_SITE_KEY: '',
		ALLOWED_ORIGINS: ''
	}));
	return (await import('./server.ts')).SERVER_CONFIG;
}

afterEach(() => {
	vi.doUnmock('$app/env/private');
	vi.resetModules();
});

describe('proxy API base', () => {
	it('preserves the local default without explicit configuration', async () => {
		expect((await config()).API_URL).toMatch(/^http:\/\/localhost:/);
	});

	it.each([
		['http://api:8080', 'http://api:8080'],
		[' HTTPS://EXAMPLE.test/service/ ', 'https://example.test/service'],
		['https://example.test/gateway/', 'https://example.test/gateway'],
		['http://[::1]:8000/', 'http://[::1]:8000']
	])('keeps the proxy base for %s', async (value, expected) => {
		expect((await config(value)).API_URL).toBe(expected);
	});

	it.each([
		'malformed-secret',
		'file:///tmp/secret',
		'https://user:secret@example.test',
		'https://secret@example.test',
		'https://example.test/?secret',
		'https://example.test/#secret',
		'https://example.test/?',
		'https://example.test/#',
		'http:secret'
	])('rejects invalid configuration without including the value (case %#)', async (value) => {
		await expect(config(value)).rejects.toThrow(
			/^API_URL must be an HTTP\(S\) base URL without credentials, query or fragment$/
		);
	});
});
