import { afterEach, describe, expect, it } from 'vitest';
import { getLocale, overwriteGetLocale } from '#lib/paraglide/runtime';
import type { JobRunOutcome } from '#lib/types';
import {
	isFailingJob,
	jobLabel,
	formatJobDate,
	getJobOutcomeLabel,
	getJobOutcomeVariant
} from './jobs';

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

describe('job outcome', () => {
	const originalGetLocale = getLocale;

	afterEach(() => {
		overwriteGetLocale(originalGetLocale);
	});

	it.each([
		['NeverRun', 'outline', 'Never run', 'Nespuštěno'],
		['Running', 'secondary', 'Running', 'Běží'],
		['Succeeded', 'successSoft', 'Succeeded', 'Úspěšné'],
		['Retrying', 'warning', 'Failing', 'Selhává'],
		['Failed', 'destructive', 'Failed', 'Neúspěšné'],
		['Unknown', 'outline', 'Unknown', 'Neznámé']
	] as const)('shows %s as %s', (outcome, variant, en, cs) => {
		expect(getJobOutcomeVariant(outcome)).toBe(variant);

		overwriteGetLocale(() => 'en');
		expect(getJobOutcomeLabel(outcome)).toBe(en);
		overwriteGetLocale(() => 'cs');
		expect(getJobOutcomeLabel(outcome)).toBe(cs);
	});

	it('shows an outcome added by a later API version as unknown', () => {
		const later = 'Skipped' as JobRunOutcome;

		overwriteGetLocale(() => 'en');
		expect(getJobOutcomeVariant(later)).toBe('outline');
		expect(getJobOutcomeLabel(later)).toBe('Unknown');
	});
});

describe('isFailingJob', () => {
	it.each(['Retrying', 'Failed', 'Running', 'Succeeded', 'NeverRun', 'Unknown'] as const)(
		'handles %s separately from a pause',
		(lastRunOutcome) => {
			expect(isFailingJob({ lastRunOutcome, isPaused: false })).toBe(
				['Failed', 'Retrying'].includes(lastRunOutcome)
			);
			expect(isFailingJob({ lastRunOutcome, isPaused: true })).toBe(false);
		}
	);
});
