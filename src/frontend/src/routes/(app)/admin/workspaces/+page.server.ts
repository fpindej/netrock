import { createApiClient } from '#lib/api';
import { error, redirect } from '@sveltejs/kit';
import { adminRoutes, routes } from '#lib/config';
import { hasPermission } from '#lib/utils';
import { isWorkspaceId } from '#lib/server/workspaces.ts';
import * as m from '#lib/paraglide/messages';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, adminRoutes.workspaces.permission))
		redirect(303, '/' + routes.dashboard);
	const pageNumber = Number(url.searchParams.get('page') ?? '1');
	const pageSize = 10;
	if (!Number.isSafeInteger(pageNumber) || pageNumber < 1 || pageNumber > 2147483647)
		error(400, m.workspace_catalog_failed());
	const { data, response } = await createApiClient(fetch, url.origin).GET(
		'/api/v1/admin/workspaces',
		{ params: { query: { pageNumber, pageSize } } }
	);
	if (!response.ok) error(response.status, m.workspace_catalog_failed());
	if (
		!data ||
		typeof data.multiple !== 'boolean' ||
		!Number.isSafeInteger(data.totalCount) ||
		data.totalCount < 0 ||
		!Array.isArray(data.items) ||
		!data.items.every(
			(item) =>
				isWorkspaceId(item.id) &&
				typeof item.name === 'string' &&
				item.name.trim() &&
				['Pending', 'Active', 'Suspended'].includes(item.status) &&
				(item.offerId === null
					? item.offerExpiresAt === null
					: isWorkspaceId(item.offerId) &&
						item.offerExpiresAt &&
						Number.isFinite(Date.parse(item.offerExpiresAt)))
		)
	)
		error(502, m.workspace_catalog_failed());
	if (pageNumber > 1 && !data.items.length) redirect(303, '/' + adminRoutes.workspaces.path);
	return { catalog: data, pageNumber, pageSize };
};
