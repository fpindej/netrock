/**
 * Tests for Mac/iOS platform detection.
 *
 * `IS_MAC` is computed at import time, so each test stubs `navigator` and
 * re-imports the module. `browser` is `true` from the global test setup.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';

async function loadIsMac(): Promise<boolean> {
	const { IS_MAC } = await import('./platform');
	return IS_MAC;
}

describe('IS_MAC', () => {
	beforeEach(() => {
		vi.resetModules();
	});

	afterEach(() => {
		vi.unstubAllGlobals();
	});

	it('detects a Mac from userAgentData', async () => {
		vi.stubGlobal('navigator', {
			userAgentData: { platform: 'macOS' },
			platform: 'MacIntel',
			maxTouchPoints: 0
		});
		expect(await loadIsMac()).toBe(true);
	});

	it('falls back to navigator.platform without userAgentData', async () => {
		vi.stubGlobal('navigator', { platform: 'MacIntel', maxTouchPoints: 0 });
		expect(await loadIsMac()).toBe(true);
	});

	it('detects an iPad in desktop mode from MacIntel with touch', async () => {
		vi.stubGlobal('navigator', {
			userAgentData: { platform: '' },
			platform: 'MacIntel',
			maxTouchPoints: 5
		});
		expect(await loadIsMac()).toBe(true);
	});

	it('is false for a non-Apple platform', async () => {
		vi.stubGlobal('navigator', { platform: 'Win32', maxTouchPoints: 0 });
		expect(await loadIsMac()).toBe(false);
	});

	it('does not throw when the browser drops navigator.platform', async () => {
		vi.stubGlobal('navigator', { maxTouchPoints: 0 });
		expect(await loadIsMac()).toBe(false);
	});
});
