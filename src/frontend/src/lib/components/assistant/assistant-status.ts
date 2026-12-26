import { createApiClient } from '#lib/api';
import type { User, AssistantStatus } from '#lib/types';
import { hasPermission, Permissions } from '#lib/utils';

/**
 * Whether the help assistant is available to the user: the server reports it configured and turned
 * on (`GET /api/v1/assistant/status`) and the user holds `assistant.use`. The authenticated layout shares this result across all entry points.
 *
 * Without the permission no request is made. Any failure counts as unavailable (fail closed), since
 * the assistant is optional. The server still checks all three conditions on every question.
 */
export async function getAssistantAvailability(
	fetch: typeof globalThis.fetch,
	origin: string,
	user: User | null | undefined
): Promise<AssistantStatus | undefined> {
	if (!hasPermission(user, Permissions.Assistant.Use)) return undefined;

	try {
		const { data, response } = await createApiClient(fetch, origin).GET('/api/v1/assistant/status');
		return response.ok && data?.isAvailable === true ? data : undefined;
	} catch {
		return undefined;
	}
}
