import { error, fail, redirect } from '@sveltejs/kit';
import type {
	WorkspaceAccess,
	WorkspaceAudit,
	WorkspaceAssistantPolicy,
	WorkspaceMembers,
	WorkspaceRoles,
	WorkspaceTransferReview,
	PendingWorkspaceInvitation
} from '#lib/types';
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
	view: 'overview' | 'members' | 'assistant' | 'audit';
	audit: WorkspaceAudit | null;
	filterMember: string | null;
	assistantPolicy: WorkspaceAssistantPolicy | null;
	members: WorkspaceMembers | null;
	transferReview: WorkspaceTransferReview | null;
	pendingInvitations: PendingWorkspaceInvitation[] | null;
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
	const view = data.isOwner ? url.searchParams.get('view') : null;
	const memberView = view === 'members';
	const empty: WorkspacePage = {
		workspace: data,
		roles: null,
		audit: null,
		filterMember: null,
		members: null,
		view: memberView ? 'members' : 'overview',
		assistantPolicy: null,
		transferReview: null,
		pendingInvitations: null
	};
	if (view === 'assistant') {
		const result = await api
			.GET('/api/v1/t/{tenantId}/assistant/policy', { params: { path: { tenantId } } })
			.catch(() => null);
		if (!result || result.response.status >= 500 || result.response.status === 429)
			return { ...empty, view: 'assistant' };
		if (result.response.status === 403) return { ...empty, workspace: await readAccess() };
		if ([401, 404].includes(result.response.status))
			error(result.response.status, m.workspace_unavailable());
		const policy = result.data;
		if (
			!result.response.ok ||
			!policy ||
			policy.membershipId !== data.membershipId ||
			!(
				policy.revision === '00000000-0000-0000-0000-000000000000' || isWorkspaceId(policy.revision)
			) ||
			![policy.isEnabled, policy.historyEnabled, policy.personalKeysEnabled].every(
				(flag) => typeof flag === 'boolean'
			) ||
			![policy.workspaceCeiling, policy.memberCeiling].every(
				(n) => Number.isSafeInteger(n) && n >= 0 && n <= 1_000_000
			) ||
			![policy.workspaceLimit, policy.memberLimit].every(
				(n) => n === null || (Number.isSafeInteger(n) && n >= 0 && n <= 1_000_000)
			)
		)
			error(502, m.workspace_unavailable());
		return { ...empty, view: 'assistant', assistantPolicy: policy };
	}
	if (!data.isOwner && !data.permissions.includes('roles.view')) return empty;
	const pageNumber =
		memberView || view === 'audit' ? Number(url.searchParams.get('page') ?? '1') : 1;
	const pageSize = 10;
	if (
		!Number.isSafeInteger(pageNumber) ||
		pageNumber < 1 ||
		(pageNumber - 1) * pageSize > 2147483647
	)
		error(400, m.workspace_unavailable());

	const route = { path: { tenantId } };
	if (view === 'audit') {
		const filterMember = url.searchParams.get('member');
		if (
			filterMember !== null &&
			(!isWorkspaceId(filterMember) || url.searchParams.getAll('member').length !== 1)
		)
			error(400, m.workspace_unavailable());
		const result = await api
			.GET('/api/v1/t/{tenantId}/audit', {
				params: {
					...route,
					query: {
						expectedMembershipId: data.membershipId,
						membershipId: filterMember ?? undefined,
						pageNumber,
						pageSize
					}
				}
			})
			.catch(() => null);
		if (!result || result.response.status >= 500 || result.response.status === 429)
			return { ...empty, view, filterMember };
		if (result.response.status === 403) return { ...empty, workspace: await readAccess() };
		if ([401, 404].includes(result.response.status))
			error(result.response.status, m.workspace_unavailable());
		const audit = result.data;
		if (
			!result.response.ok ||
			!audit ||
			audit.tenantId !== tenantId ||
			audit.membershipId !== data.membershipId ||
			audit.pageNumber !== pageNumber ||
			audit.pageSize !== pageSize ||
			!Number.isSafeInteger(audit.totalCount) ||
			!Array.isArray(audit.items) ||
			audit.items.length > pageSize ||
			audit.totalCount < audit.items.length ||
			!audit.items.every(
				(row) =>
					Boolean(row) &&
					isWorkspaceId(row.actorMembershipId) &&
					typeof row.action === 'string' &&
					typeof row.occurredAt === 'string' &&
					Number.isFinite(Date.parse(row.occurredAt)) &&
					(row.targetType === null
						? row.targetId === null
						: ['Membership', 'Role', 'Invitation', 'OwnershipTransfer'].includes(row.targetType) &&
							isWorkspaceId(row.targetId)) &&
					(!filterMember ||
						row.actorMembershipId === filterMember ||
						(row.targetType === 'Membership' && row.targetId === filterMember))
			)
		)
			error(502, m.workspace_unavailable());
		return { ...empty, view, audit, filterMember };
	}
	const [result, list, transfers, invites] = await Promise.all([
		api.GET('/api/v1/t/{tenantId}/roles', { params: { path: { tenantId } } }).catch(() => null),
		memberView
			? api
					.GET('/api/v1/t/{tenantId}/members', {
						params: { path: { tenantId }, query: { pageNumber, pageSize } }
					})
					.catch(() => null)
			: null,
		memberView
			? api.GET('/api/v1/t/{tenantId}/ownership-transfers', { params: route }).catch(() => null)
			: null,
		memberView
			? api.GET('/api/v1/t/{tenantId}/invitations', { params: route }).catch(() => null)
			: null
	]);
	// A lost session or membership takes precedence even if another read timed out.
	const reads = [result, list, transfers, invites];
	for (const read of reads) {
		if (read && [401, 404].includes(read.response.status))
			error(read.response.status, m.workspace_unavailable());
	}
	if (reads.some((read) => read?.response.status === 403))
		return { ...empty, workspace: await readAccess(), view: 'overview' };
	if (!result || result.response.status >= 500 || result.response.status === 429) return empty;
	if (
		!result.response.ok ||
		result.data?.membershipId !== data.membershipId ||
		!Array.isArray(result.data.roles) ||
		!Array.isArray(result.data.grantablePermissions)
	)
		error(502, m.workspace_unavailable());
	if (data.isOwner !== result.data.canManage)
		return { ...empty, workspace: await readAccess(), view: 'overview' };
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
				typeof row.canManage === 'boolean' &&
				typeof row.canGrantRoles === 'boolean'
		)
	)
		error(502, m.workspace_unavailable());
	if (pageNumber > 1 && !members.items.length) redirect(303, '/t/' + tenantId + '?view=members');
	// An unavailable review must not be interpreted as permission to create a new offer.
	const transferReview = transfers?.response.ok ? transfers.data : null;
	const pending = invites?.response.ok ? invites.data : null;
	if (
		transfers?.response.ok &&
		(!transferReview ||
			transferReview.tenantId !== tenantId ||
			transferReview.membershipId !== data.membershipId ||
			!validTransfer(transferReview.transfer))
	)
		error(502, m.workspace_unavailable());
	if (
		invites?.response.ok &&
		(!pending ||
			pending.tenantId !== tenantId ||
			pending.membershipId !== data.membershipId ||
			!Array.isArray(pending.items) ||
			!pending.items.every(validInvitation) ||
			new Set(pending.items.map((i) => i.id)).size !== pending.items.length)
	)
		error(502, m.workspace_unavailable());
	return {
		...empty,
		roles: result.data,
		members,
		transferReview: transferReview ?? null,
		pendingInvitations: pending?.items ?? null
	};
};

function validTransfer(value: WorkspaceTransferReview['transfer'] | undefined) {
	return (
		value === null ||
		(isWorkspaceId(value?.id) &&
			isWorkspaceId(value.recipientMembershipId) &&
			typeof value.expiresAt === 'string' &&
			Number.isFinite(Date.parse(value.expiresAt)) &&
			typeof value.canReplace === 'boolean' &&
			typeof value.canWithdraw === 'boolean')
	);
}

function validInvitation(value: PendingWorkspaceInvitation | null) {
	return (
		isWorkspaceId(value?.id) &&
		typeof value.email === 'string' &&
		value.email.trim().length > 0 &&
		typeof value.expiresAt === 'string' &&
		Number.isFinite(Date.parse(value.expiresAt)) &&
		(value.roleId === null
			? value.roleName === null
			: isWorkspaceId(value.roleId) &&
				typeof value.roleName === 'string' &&
				value.roleName.trim().length > 0)
	);
}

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
