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
		if (
			response.ok &&
			data?.isAvailable === true &&
			isWorkspaceId(data.membershipId) &&
			!data.toolsEnabled &&
			!data.actionsEnabled
		)
			return data;
	} catch {
		// The workspace remains usable when the optional assistant is down.
	}
	return undefined;
}
