import { createApiClient } from '#lib/api';
import type { WorkspaceDestination } from '#lib/types';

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
