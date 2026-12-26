import { vi } from 'vitest';

// Global mocks for SvelteKit $app/* modules.
// These provide sensible defaults that individual tests can override via vi.mocked().
// Server env config is NOT mocked here: mock '#lib/config/server.ts' per test.

vi.mock('$app/navigation', () => ({
	goto: vi.fn(),
	refreshAll: vi.fn(),
	beforeNavigate: vi.fn(),
	afterNavigate: vi.fn()
}));

// Mirrors Kit 3 `resolve` for the pathnames the app passes: the root prefix is added
// and no base path is configured.
vi.mock('$app/paths', () => ({
	resolve: vi.fn((path: string) => `/${path}`)
}));

vi.mock('$app/env', () => ({
	browser: true,
	dev: false,
	building: false,
	version: 'test'
}));

vi.mock('$app/state', () => ({
	page: {
		url: new URL('http://localhost'),
		params: {},
		route: { id: '' },
		status: 200,
		error: null,
		data: {},
		state: {},
		form: null
	},
	navigating: { from: null, to: null, type: null, willUnload: null, delta: null, complete: null },
	updated: { check: vi.fn() }
}));
