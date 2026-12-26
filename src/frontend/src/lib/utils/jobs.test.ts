import { afterEach, describe, expect, it } from 'vitest';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import { jobLabel, formatJobDate } from './jobs';

it('names known jobs and preserves a custom job identifier', () => {
	expect(jobLabel('expired-refresh-token-cleanup')).toBe('Expired session cleanup');
	expect(jobLabel('custom-export')).toBe('custom-export');
});

describe('formatJobDate', () => {
	// Midday UTC keeps the calendar day the same in every common test timezone
	const DATE = '2026-03-15T12:00:00Z';
	const originalGetLocale = getLocale;

	afterEach(() => {
		overwriteGetLocale(originalGetLocale);
	});

	it('returns the fallback for a missing date', () => {
		expect(formatJobDate(null)).toBe('-');
		expect(formatJobDate(undefined, 'Never')).toBe('Never');
	});

	it('formats in the app language, not the runtime default', () => {
		overwriteGetLocale(() => 'en');
		expect(formatJobDate(DATE)).toContain('3/15/2026');

		overwriteGetLocale(() => 'cs');
		expect(formatJobDate(DATE)).toContain('15. 3. 2026');
	});
});
