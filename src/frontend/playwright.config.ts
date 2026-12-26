import { defineConfig, devices } from '@playwright/test';
import { environment } from './e2e/support/environment.ts';

/** Smoke tests against a running AppHost. See "End-to-end smoke tests" in README.md. */
export default defineConfig({
	testDir: './e2e',
	// Every test creates its own accounts, so tests never wait for each other.
	fullyParallel: true,
	workers: process.env.CI ? 2 : undefined,
	forbidOnly: Boolean(process.env.CI),
	// A flaky test must fail, not pass on the second try.
	retries: 0,
	// The first tests on a freshly started stack wait for Vite to compile every page they open. A
	// stuck step still fails early, on its own shorter timeout.
	timeout: 120_000,
	expect: { timeout: 10_000 },
	reporter: process.env.CI ? [['list'], ['github']] : 'list',
	use: {
		actionTimeout: 15_000,
		baseURL: environment.baseUrl,
		locale: 'en-US',
		contextOptions: { reducedMotion: 'reduce' },
		// Traces hold typed passwords, tokens and email links: only run against throwaway data.
		trace: 'retain-on-failure'
	},
	projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }]
});
