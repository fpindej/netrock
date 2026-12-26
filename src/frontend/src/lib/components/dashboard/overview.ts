import type { AuditEvent, Job } from '#lib/types';

/** Only consecutive successful sign-ins by the same known actor on the same local day can collapse. */
export function groupActivity(events: AuditEvent[]) {
	const rows: { event: AuditEvent; times: string[] }[] = [];
	for (const event of events) {
		const last = rows.at(-1);
		if (
			last &&
			event.userId &&
			event.action === 'LoginSuccess' &&
			last.event.action === event.action &&
			last.event.userId === event.userId &&
			new Date(event.createdAt).toDateString() === new Date(last.event.createdAt).toDateString()
		) {
			last.times.push(event.createdAt);
		} else rows.push({ event, times: [event.createdAt] });
	}
	return rows.slice(0, 4);
}

export function upcomingJobs(jobs: Job[], now: Date) {
	return jobs
		.flatMap(({ id, isPaused, nextExecution }) =>
			!isPaused && nextExecution && Date.parse(nextExecution) > now.getTime()
				? [{ id, nextExecution }]
				: []
		)
		.sort((a, b) => Date.parse(a.nextExecution) - Date.parse(b.nextExecution))
		.slice(0, 3);
}
