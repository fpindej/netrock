import { getLocale } from '#lib/paraglide/runtime';

import * as m from '#lib/paraglide/messages';

const DAY_MS = 24 * 60 * 60 * 1000;

function startOfDay(date: Date): number {
	return new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime();
}

function capitalize(text: string, locale: string): string {
	return text.charAt(0).toLocaleUpperCase(locale) + text.slice(1);
}

/**
 * A compact time for a Home list, in the app language and the browser's time zone: the time of
 * day for today ("14:08"), "Yesterday", the weekday within the last week ("Mon") and the date
 * before that. Lists show the full date and time on hover.
 */
export function formatEventTime(date: string, now: Date = new Date()): string {
	const locale = getLocale();
	const value = new Date(date);
	const daysAgo = Math.round((startOfDay(now) - startOfDay(value)) / DAY_MS);

	if (daysAgo <= 0) {
		return value.toLocaleTimeString(locale, { hour: '2-digit', minute: '2-digit' });
	}
	if (daysAgo === 1) {
		return capitalize(
			new Intl.RelativeTimeFormat(locale, { numeric: 'auto' }).format(-1, 'day'),
			locale
		);
	}
	if (daysAgo < 7) {
		return capitalize(value.toLocaleDateString(locale, { weekday: 'short' }), locale);
	}
	return value.toLocaleDateString(locale, { month: 'short', day: 'numeric' });
}

/** The time of day a greeting refers to, from the browser's clock. */
export type DayPart = 'morning' | 'afternoon' | 'evening';

/** Morning from 5:00, afternoon from 12:00, evening from 18:00 until 5:00. */
export function getDayPart(now: Date): DayPart {
	const hour = now.getHours();
	if (hour >= 5 && hour < 12) return 'morning';
	if (hour >= 12 && hour < 18) return 'afternoon';
	return 'evening';
}

/** The date above the Home greeting ("Saturday, 26 December"), in the app language. */
export function formatHomeDate(now: Date): string {
	return now.toLocaleDateString(getLocale(), { weekday: 'long', day: 'numeric', month: 'long' });
}

export function formatNextRun(date: string, now: Date): string {
	const value = new Date(date);
	const options: Intl.DateTimeFormatOptions = { hour: '2-digit', minute: '2-digit' };
	if (startOfDay(value) === startOfDay(now))
		return m.home_today({ time: value.toLocaleTimeString(getLocale(), options) });
	return value.toLocaleString(getLocale(), { ...options, month: 'short', day: 'numeric' });
}
