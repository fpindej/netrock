import { SvelteSet } from 'svelte/reactivity';
import { getErrorCode } from '#lib/api/error-handling.ts';
import { toast } from '#lib/components/ui/sonner';
import * as m from '#lib/paraglide/messages';
import type { AuditEvent, AuditEventPage } from '#lib/types';

/** Why the timeline has no events to show. `code` is the ProblemDetails code of a 403. */
export type AuditTimelineFailure =
	{ kind: 'forbidden'; code: string | null } | { kind: 'notFound' } | { kind: 'error' };

interface AuditPageResult {
	data?: AuditEventPage;
	error?: unknown;
	response: Response;
}

/** Statuses after which the caller may no longer see the events already loaded. */
const ACCESS_LOST_STATUSES = new Set([401, 403, 404]);

function toFailure(result: AuditPageResult | null): AuditTimelineFailure {
	if (result?.response.status === 403) {
		return { kind: 'forbidden', code: getErrorCode(result.error) };
	}
	return { kind: result?.response.status === 404 ? 'notFound' : 'error' };
}

/**
 * Creates the paged state behind an audit timeline. A failed first page is reported in `failure`;
 * a failed older page keeps the events shown, unless the caller lost access to them.
 *
 * Call `load` from an `$effect` and return `reset` as its cleanup. `load` calls `fetchPage`
 * synchronously and only writes state before that, so the effect tracks what `fetchPage` reads
 * and nothing else.
 */
export function createAuditTimeline(fetchPage: (pageNumber: number) => Promise<AuditPageResult>) {
	let events = $state<AuditEvent[]>([]);
	let loading = $state(true);
	let loadingMore = $state(false);
	let hasMore = $state(false);
	let failure = $state<AuditTimelineFailure | null>(null);
	let pageNumber = 1;
	let session = 0;

	function reset() {
		session++;
		events = [];
		loading = true;
		loadingMore = false;
		hasMore = false;
		failure = null;
	}

	function fail(reason: AuditTimelineFailure) {
		reset();
		loading = false;
		failure = reason;
	}

	async function request(page: number): Promise<AuditPageResult | null> {
		try {
			return await fetchPage(page);
		} catch {
			return null;
		}
	}

	return {
		get events() {
			return events;
		},
		get loading() {
			return loading;
		},
		get loadingMore() {
			return loadingMore;
		},
		get hasMore() {
			return hasMore;
		},
		get failure() {
			return failure;
		},
		reset,
		async load() {
			reset();
			const current = session;
			const result = await request(1);
			if (current !== session) return;

			if (!result?.data) {
				fail(toFailure(result));
				return;
			}
			events = result.data.items;
			pageNumber = result.data.pageNumber;
			hasMore = result.data.hasNextPage;
			loading = false;
		},
		async loadMore() {
			loadingMore = true;
			const current = session;
			const result = await request(pageNumber + 1);
			if (current !== session) return;

			loadingMore = false;
			if (result?.data) {
				const seen = new SvelteSet(events.map((event) => event.id));
				events = [...events, ...result.data.items.filter((event) => !seen.has(event.id))];
				pageNumber = result.data.pageNumber;
				hasMore = result.data.hasNextPage;
				return;
			}

			const status = result?.response.status;
			if (status !== undefined && ACCESS_LOST_STATUSES.has(status)) {
				fail(toFailure(result));
			} else if (status !== 502 && status !== 503) {
				// The backend monitor already swaps a 502 or 503 for the error page
				toast.error(m.audit_timeline_loadMoreError());
			}
		}
	};
}
