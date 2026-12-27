import { error, fail, redirect } from '@sveltejs/kit';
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

export const load: PageServerLoad = async ({ fetch, params, parent, url, request }) => {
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
	if (!data.isOwner && !data.permissions.includes('roles.view'))
		return { workspace: data, roles: null };
	const result = await api
		.GET('/api/v1/t/{tenantId}/roles', { params: { path: { tenantId } } })
		.catch(() => null);
	if (!result || result.response.status >= 500 || result.response.status === 429)
		return { workspace: data, roles: null };
	// An owner may have become a reader, or a reader may have lost the grant,
	// between admission and the inventory read. Discard both snapshots and recheck once.
	if (result.response.status === 403) return { workspace: await readAccess(), roles: null };
	if ([401, 404].includes(result.response.status))
		error(result.response.status, m.workspace_unavailable());
	if (
		!result.response.ok ||
		result.data?.membershipId !== data.membershipId ||
		!Array.isArray(result.data.roles) ||
		!Array.isArray(result.data.grantablePermissions)
	)
		error(502, m.workspace_unavailable());
	if (data.isOwner !== result.data.canManage) return { workspace: await readAccess(), roles: null };
	return { workspace: data, roles: result.data };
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
