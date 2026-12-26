import { AUDIT_ACTIONS, AUDIT_TARGET_TYPES } from './audit.ts';

/**
 * Filters of the audit log page as they appear in the URL. Empty string means "any". Dates are
 * calendar days (`YYYY-MM-DD`) read as UTC days, because the server load renders the page and
 * cannot know the browser's time zone.
 */
export interface AuditLogFilters {
	actor: string;
	action: string;
	targetType: string;
	targetId: string;
	from: string;
	to: string;
}

/** A field of {@link AuditLogFilters}. */
export type AuditLogFilterKey = keyof AuditLogFilters;

/** URL search parameter of each filter. */
export const AUDIT_LOG_PARAMS: Readonly<Record<AuditLogFilterKey, string>> = {
	actor: 'actor',
	action: 'action',
	targetType: 'targetType',
	targetId: 'targetId',
	from: 'from',
	to: 'to'
};

/** URL search parameter of the page number. */
export const AUDIT_LOG_PAGE_PARAM = 'page';

/** Events per page of the audit log. */
export const AUDIT_LOG_PAGE_SIZE = 20;

/** No filter set. */
export const EMPTY_AUDIT_LOG_FILTERS: Readonly<AuditLogFilters> = {
	actor: '',
	action: '',
	targetType: '',
	targetId: '',
	from: '',
	to: ''
};

const GUID_PATTERN = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const DAY_PATTERN = /^\d{4}-\d{2}-\d{2}$/;

/** Whether the value is a GUID in its canonical 8-4-4-4-12 form. */
export function isGuid(value: string): boolean {
	return GUID_PATTERN.test(value);
}

/** Whether the value is a real calendar day in `YYYY-MM-DD` form (rejects 2026-02-30). */
export function isCalendarDay(value: string): boolean {
	if (!DAY_PATTERN.test(value) || value.startsWith('0000-')) return false;
	const date = new Date(`${value}T00:00:00Z`);
	return !Number.isNaN(date.getTime()) && date.toISOString().startsWith(value);
}

/** Whether both days are set and the range ends before it starts. */
export function isRangeReversed(filters: Pick<AuditLogFilters, 'from' | 'to'>): boolean {
	return filters.from !== '' && filters.to !== '' && filters.to < filters.from;
}

/** Whether any filter is set. */
export function hasAuditLogFilters(filters: AuditLogFilters): boolean {
	return Object.values(filters).some((value) => value !== '');
}

/**
 * Reads the filters and page from the URL. A value the API would reject (unknown action or target
 * type, malformed id or day) is dropped rather than failing the page, so a hand-edited or stale
 * link still opens. A reversed range is kept so the page can say why nothing loads.
 */
export function parseAuditLogParams(params: URLSearchParams): {
	filters: AuditLogFilters;
	page: number;
} {
	const read = (key: AuditLogFilterKey, valid: (value: string) => boolean): string => {
		const value = params.get(AUDIT_LOG_PARAMS[key])?.trim() ?? '';
		return valid(value) ? value : '';
	};

	const pageValue = Number(params.get(AUDIT_LOG_PAGE_PARAM));
	// The API uses a signed 32-bit offset for Skip.
	const maxPage = Math.floor(2_147_483_647 / AUDIT_LOG_PAGE_SIZE) + 1;
	const page =
		Number.isInteger(pageValue) && pageValue >= 1 && pageValue <= maxPage ? pageValue : 1;

	return {
		filters: {
			actor: read('actor', isGuid),
			action: read('action', (value) => AUDIT_ACTIONS.includes(value)),
			targetType: read('targetType', (value) => AUDIT_TARGET_TYPES.includes(value)),
			targetId: read('targetId', isGuid),
			from: read('from', isCalendarDay),
			to: read('to', isCalendarDay)
		},
		page
	};
}

/**
 * Builds the URL search string for the filters and page: only set filters, and the page only
 * past the first, so a filter change that resets paging leaves no `page` behind.
 */
export function toAuditLogSearch(filters: AuditLogFilters, page = 1): string {
	const params = new URLSearchParams();
	for (const key of Object.keys(AUDIT_LOG_PARAMS) as AuditLogFilterKey[]) {
		const value = filters[key].trim();
		if (value) params.set(AUDIT_LOG_PARAMS[key], value);
	}
	if (page > 1) params.set(AUDIT_LOG_PAGE_PARAM, String(page));
	const search = params.toString();
	return search ? `?${search}` : '';
}

/** Query of `GET /api/v1/admin/audit`. */
export interface AuditLogQuery {
	actorUserId?: string;
	action?: string;
	targetEntityType?: string;
	targetEntityId?: string;
	from?: string;
	to?: string;
	pageNumber: number;
	pageSize: number;
}

/**
 * Turns parsed filters into the API query. `from` is the start of its UTC day and `to` the last
 * microsecond of its UTC day (the database precision), so both days are included.
 */
export function toAuditLogQuery(filters: AuditLogFilters, page: number): AuditLogQuery {
	return {
		actorUserId: filters.actor || undefined,
		action: filters.action || undefined,
		targetEntityType: filters.targetType || undefined,
		targetEntityId: filters.targetId || undefined,
		from: filters.from ? `${filters.from}T00:00:00.000Z` : undefined,
		to: filters.to ? `${filters.to}T23:59:59.999999Z` : undefined,
		pageNumber: page,
		pageSize: AUDIT_LOG_PAGE_SIZE
	};
}
