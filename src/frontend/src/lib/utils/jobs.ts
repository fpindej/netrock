import * as m from '#lib/paraglide/messages';
import { getLocale } from '#lib/paraglide/runtime';
import type { Job, JobRunOutcome } from '#lib/types';

type BadgeVariant = 'successSoft' | 'secondary' | 'warning' | 'destructive' | 'outline';

/**
 * Format a nullable date string for job-related display, in the app language.
 *
 * @param date   - ISO date string, null, or undefined
 * @param fallback - Text to show when the date is absent (defaults to '-')
 */
export function formatJobDate(date: string | null | undefined, fallback: string = '-'): string {
	if (!date) return fallback;
	return new Date(date).toLocaleString(getLocale());
}

/**
 * Map a job execution status to a Badge variant.
 */
export function getJobStatusVariant(status: string | null | undefined): BadgeVariant {
	switch (status) {
		case 'Succeeded':
			return 'successSoft';
		case 'Failed':
			return 'destructive';
		case 'Processing':
			return 'secondary';
		default:
			return 'outline';
	}
}

/**
 * Map a job execution status to a human-readable i18n label.
 */
export function getJobStatusLabel(status: string | null | undefined): string {
	switch (status) {
		case 'Succeeded':
			return m.admin_jobs_status_succeeded();
		case 'Failed':
			return m.admin_jobs_status_failed();
		case 'Processing':
			return m.admin_jobs_status_running();
		default:
			return status ?? m.admin_jobs_status_idle();
	}
}

/**
 * Map the outcome of a job's latest run to a Badge variant. The pause state is shown apart from it.
 */
export function getJobOutcomeVariant(outcome: JobRunOutcome): BadgeVariant {
	switch (outcome) {
		case 'Succeeded':
			return 'successSoft';
		case 'Retrying':
			return 'warning';
		case 'Failed':
			return 'destructive';
		case 'Running':
			return 'secondary';
		default:
			return 'outline';
	}
}

/**
 * Map the outcome of a job's latest run to an i18n label. An outcome added by a later API version reads as unknown.
 */
export function getJobOutcomeLabel(outcome: JobRunOutcome): string {
	switch (outcome) {
		case 'NeverRun':
			return m.admin_jobs_outcome_neverRun();
		case 'Running':
			return m.admin_jobs_status_running();
		case 'Succeeded':
			return m.admin_jobs_status_succeeded();
		case 'Retrying':
			return m.admin_jobs_outcome_retrying();
		case 'Failed':
			return m.admin_jobs_status_failed();
		default:
			return m.admin_jobs_outcome_unknown();
	}
}

/**
 * Format an HH:MM:SS duration string into a compact human-readable form.
 */
export function formatJobDuration(duration: string | null | undefined): string {
	if (!duration) return '-';
	const match = duration.match(/(\d+):(\d+):(\d+)/);
	if (!match?.[1] || !match[2] || !match[3]) return duration;
	const hours = parseInt(match[1]);
	const minutes = parseInt(match[2]);
	const seconds = parseInt(match[3]);
	if (hours > 0) return `${hours}h ${minutes}m ${seconds}s`;
	if (minutes > 0) return `${minutes}m ${seconds}s`;
	return `${seconds}s`;
}

/** Share localized names across Home and Jobs, keeping custom IDs intact. */
export function jobLabel(id: string) {
	switch (id) {
		case 'assistant-history-cleanup':
			return m.assistant_history_cleanup();
		case 'expired-refresh-token-cleanup':
			return m.home_refreshCleanup();
		case 'expired-email-token-cleanup':
			return m.home_emailCleanup();
		case 'expired-two-factor-challenge-cleanup':
			return m.home_twoFactorCleanup();
		default:
			return id;
	}
}

/** A pause stops future runs, so it is distinct from an active failure on Home. */
export function isFailingJob(job: Pick<Job, 'isPaused' | 'lastRunOutcome'>): boolean {
	return !job.isPaused && (job.lastRunOutcome === 'Failed' || job.lastRunOutcome === 'Retrying');
}
