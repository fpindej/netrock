import { error } from '@sveltejs/kit';
import * as m from '#lib/paraglide/messages';
import { createApiClient } from '#lib/api';
import type { AssistantStatus, WorkspaceDestination } from '#lib/types';

/** Match the API's canonical route constraint before building any API path. */
export function isWorkspaceId(value: unknown): value is string {
	return (
		typeof value === 'string' &&
		value !== '00000000-0000-0000-0000-000000000000' &&
		/^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(value)
	);
}

/** Discovery failure must leave account recovery and operator tools reachable. */
export async function getWorkspaceDestinations(
	fetch: typeof globalThis.fetch,
	origin: string
): Promise<WorkspaceDestination[] | null> {
	try {
		const { data, response } = await createApiClient(fetch, origin).GET(
			'/api/v1/account/workspaces'
		);
		return response.ok &&
			Array.isArray(data) &&
			data.every((w) => isWorkspaceId(w.tenantId) && typeof w.name === 'string')
			? data
			: null;
	} catch {
		return null;
	}
}

/** The API revalidates the membership. Global permissions neither grant nor veto workspace access. */
export async function getWorkspaceAssistant(
	fetch: typeof globalThis.fetch,
	origin: string,
	tenantId: string
): Promise<AssistantStatus | undefined> {
	if (!isWorkspaceId(tenantId)) return undefined;
	try {
		const { data, response } = await createApiClient(fetch, origin).GET(
			'/api/v1/t/{tenantId}/assistant/status',
			{ params: { path: { tenantId } } }
		);
		if (response.ok && data?.isAvailable === true && isWorkspaceId(data.membershipId)) return data;
	} catch {
		// The workspace remains usable when the optional assistant is down.
	}
	return undefined;
}

// Match the API selector rules even though the proxy forwards only the canonical path.
export function hasCompetingSelector(request: Request, url: URL) {
	return (
		request.headers.has('x-tenant-id') ||
		request.headers.has('x-workspace-id') ||
		Array.from(url.searchParams.keys()).some((key) => /^(tenantId|workspaceId)$/i.test(key))
	);
}

/** Every workspace page returns its own checked authority, including on query changes. */
export async function readWorkspaceAccess({
	fetch,
	params,
	url,
	request
}: {
	fetch: typeof globalThis.fetch;
	params: { tenantId: string };
	url: URL;
	request: Request;
}) {
	if (hasCompetingSelector(request, url)) error(400, m.workspace_unavailable());
	const { tenantId } = params;
	if (!isWorkspaceId(tenantId)) error(404, m.workspace_unavailable());
	const api = createApiClient(fetch, url.origin);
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
		typeof data.canManageMembers !== 'boolean' ||
		(data.isOwner && !data.canManageMembers) ||
		!Array.isArray(data.permissions) ||
		!data.permissions.every((permission) => typeof permission === 'string')
	)
		error(
			[401, 403, 404].includes(response.status) ? response.status : 502,
			m.workspace_unavailable()
		);
	return data;
}
