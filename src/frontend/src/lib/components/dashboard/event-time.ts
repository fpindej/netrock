import { getLocale } from '#lib/paraglide/runtime';

/**
 * A compact time for a dashboard event list: the time of day for an event from today, the date
 * otherwise, both in the app language and the browser's time zone. Lists show the full date and
 * time on hover.
 */
export function formatEventTime(date: string, now: Date = new Date()): string {
	const value = new Date(date);
	const sameDay = value.toDateString() === now.toDateString();
	return value.toLocaleString(
		getLocale(),
		sameDay ? { hour: '2-digit', minute: '2-digit' } : { month: 'short', day: 'numeric' }
	);
}
