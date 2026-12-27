import { error, fail, redirect } from '@sveltejs/kit';
import type { WorkspaceAccess, WorkspaceMembers, WorkspaceRoles } from '#lib/types';
import { createApiClient } from '#lib/api';
import { isWorkspaceId } from '#lib/server/workspaces.ts';
import * as m from '#lib/paraglide/messages';
import type { Actions, PageServerLoad } from './$types';

// Match the API selector rules even though the proxy forwards only the canonical path.
function hasCompetingSelector(request: Request, url: URL) {
	return (
		request.headers.has('x-tenant-id') ||
		request.headers.has('x-workspace-id') ||
		Array.from(url.searchParams.keys()).some((key) => /^(tenantId|workspaceId)$/i.test(key))
	);
}

interface WorkspacePage {
	workspace: WorkspaceAccess;
	roles: WorkspaceRoles | null;
	memberView: boolean;
	members: WorkspaceMembers | null;
}

export const load: PageServerLoad = async ({
	fetch,
	params,
	parent,
	url,
	request
}): Promise<WorkspacePage> => {
	await parent();
	if (hasCompetingSelector(request, url)) error(400, m.workspace_unavailable());
	const { tenantId } = params;
	if (!isWorkspaceId(tenantId)) error(404, m.workspace_unavailable());
	const api = createApiClient(fetch, url.origin);
	async function readAccess() {
		const { response, data } = await api.GET('/api/v1/t/{tenantId}/authority', {
			params: { path: { tenantId } }
		});
		if (
			!response.ok ||
			!data ||
			data.tenantId !== tenantId ||
			!isWorkspaceId(data.membershipId) ||
			typeof data.name !== 'string' ||
			!data.name.trim() ||
			typeof data.isOwner !== 'boolean' ||
			!Array.isArray(data.permissions) ||
			!data.permissions.every((permission) => typeof permission === 'string')
		)
			error(
				[401, 403, 404].includes(response.status) ? response.status : 502,
				m.workspace_unavailable()
			);
		return data;
	}
	const data = await readAccess();
	const memberView = data.isOwner && url.searchParams.get('view') === 'members';
	const empty = { workspace: data, roles: null, members: null, memberView };
	if (!data.isOwner && !data.permissions.includes('roles.view')) return empty;
	const pageNumber = memberView ? Number(url.searchParams.get('page') ?? '1') : 1;
	const pageSize = 10;
	if (
		!Number.isSafeInteger(pageNumber) ||
		pageNumber < 1 ||
		(pageNumber - 1) * pageSize > 2147483647
	)
		error(400, m.workspace_unavailable());

	const [result, list] = await Promise.all([
		api.GET('/api/v1/t/{tenantId}/roles', { params: { path: { tenantId } } }).catch(() => null),
		memberView
			? api
					.GET('/api/v1/t/{tenantId}/members', {
						params: { path: { tenantId }, query: { pageNumber, pageSize } }
					})
					.catch(() => null)
			: null
	]);
	// A lost session or membership takes precedence even if another read timed out.
	for (const read of [result, list]) {
		if (read && [401, 404].includes(read.response.status))
			error(read.response.status, m.workspace_unavailable());
	}
	if (result?.response.status === 403 || list?.response.status === 403)
		return { ...empty, workspace: await readAccess(), memberView: false };
	if (!result || result.response.status >= 500 || result.response.status === 429) return empty;
	if (
		!result.response.ok ||
		result.data?.membershipId !== data.membershipId ||
		!Array.isArray(result.data.roles) ||
		!Array.isArray(result.data.grantablePermissions)
	)
		error(502, m.workspace_unavailable());
	if (data.isOwner !== result.data.canManage)
		return { ...empty, workspace: await readAccess(), memberView: false };
	if (!list || list.response.status >= 500 || list.response.status === 429)
		return { ...empty, roles: result.data };

	const members = list.data;
	if (
		!list.response.ok ||
		!members ||
		members.tenantId !== tenantId ||
		members.membershipId !== data.membershipId ||
		members.pageNumber !== pageNumber ||
		members.pageSize !== pageSize ||
		!Number.isSafeInteger(members.totalCount) ||
		members.totalCount < 0 ||
		!Array.isArray(members.items) ||
		members.items.length > pageSize ||
		!members.items.every(
			(row) =>
				isWorkspaceId(row.membershipId) &&
				Array.isArray(row.roleIds) &&
				row.roleIds.every(isWorkspaceId) &&
				typeof row.isOwner === 'boolean' &&
				typeof row.isSuspended === 'boolean' &&
				typeof row.canManage === 'boolean'
		)
	)
		error(502, m.workspace_unavailable());
	if (pageNumber > 1 && !members.items.length) redirect(303, '/t/' + tenantId + '?view=members');
	return { ...empty, roles: result.data, members };
};

export const actions = {
	default: async ({ request, params, fetch, url }) => {
		const { tenantId } = params;
		if (hasCompetingSelector(request, url))
			return fail(400, { message: m.workspace_unavailable() });
		const fields = await request.formData();
		const expectedMembershipId = fields.get('membership');
		const raw = fields.get('name');
		if (
			!isWorkspaceId(tenantId) ||
			!isWorkspaceId(expectedMembershipId) ||
			Array.from(fields.keys()).some((key) => !['workspace', 'membership', 'name'].includes(key)) ||
			fields.get('workspace') !== tenantId ||
			['workspace', 'membership', 'name'].some((key) => fields.getAll(key).length !== 1)
		)
			return fail(400, { message: m.workspace_unavailable() });
		const name = typeof raw === 'string' ? raw.trim() : '';
		if (!name || name.length > 128 || /[\p{Cc}\u2028\u2029]/u.test(name))
			return fail(400, { message: m.workspace_invalid() });

		// The rendered form and the URL must agree. Only the API can authorize this membership.
		let response: Response;
		try {
			({ response } = await createApiClient(fetch, url.origin).PUT('/api/v1/t/{tenantId}/name', {
				params: { path: { tenantId } },
				body: { expectedMembershipId, name }
			}));
		} catch {
			// A lost acknowledgment can follow a successful commit. Never replay here.
			return fail(502, { message: m.workspace_unknown() });
		}
		if (response.status === 204) redirect(303, '/t/' + tenantId);
		if (response.status === 400) return fail(400, { message: m.workspace_invalid() });
		if (response.status === 403)
			return fail(403, { message: m.workspace_changed(), recheck: true });
		if (response.status === 409) return fail(409, { message: m.error_workspaceChangeBusy() });
		if ([401, 404].includes(response.status)) error(response.status, m.workspace_unavailable());
		return fail(502, { message: m.workspace_unknown() });
	}
} satisfies Actions;
