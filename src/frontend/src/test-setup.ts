import { vi } from 'vitest';

// Global mocks for SvelteKit $app/* modules.
// These provide sensible defaults that individual tests can override via vi.mocked().
// Server env config is NOT mocked here: mock '#lib/config/server.ts' per test.

vi.mock('$app/navigation', () => ({
	goto: vi.fn(),
	refreshAll: vi.fn(),
	beforeNavigate: vi.fn(),
	afterNavigate: vi.fn(),
	onNavigate: vi.fn()
}));

// Mirrors Kit 3 `resolve`: a leading `/` marks a route ID (group segments drop out),
// anything else is a pathname that gets the root prefix. No base path is configured.
vi.mock('$app/paths', () => ({
	resolve: vi.fn((id: string) =>
		id.startsWith('/') ? id.replace(/\/\([^/]+\)/g, '') || '/' : `/${id}`
	)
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
	navigating: null,
	updated: { check: vi.fn() }
}));
