import { createApiClient } from '#lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config';
import {
	AUDIT_LOG_PAGE_SIZE,
	hasPermission,
	isRangeReversed,
	parseAuditLogParams,
	toAuditLogQuery
} from '#lib/utils';
import type { AuditEventPage } from '#lib/types';
import * as m from '#lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.audit.permission)) {
		throw redirect(303, `/${routes.dashboard}`);
	}

	const { filters, page } = parseAuditLogParams(url.searchParams);

	// The API rejects a reversed range; the filter form explains it instead of an error page
	if (isRangeReversed(filters)) {
		const empty: AuditEventPage = {
			items: [],
			totalCount: 0,
			pageNumber: 1,
			pageSize: AUDIT_LOG_PAGE_SIZE,
			totalPages: 0,
			hasPreviousPage: false,
			hasNextPage: false
		};
		return { events: empty, filters };
	}

	const client = createApiClient(fetch, url.origin);
	const result = await client
		.GET('/api/v1/admin/audit', {
			params: { query: toAuditLogQuery(filters, page) }
		})
		.catch(() => null);

	// Keep the investigation URL and editable filters on transient failures.
	if (!result || result.response.status >= 500) return { events: null, filters };
	const { data, response } = result;
	if (!response.ok) {
		throw error(response.status, m.serverError_failedToLoadAuditLog());
	}
	return { events: data ?? null, filters };
};
