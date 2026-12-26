import { createApiClient } from '#lib/api';
import { hasPermission, Permissions } from '#lib/utils';
import type { PageServerLoad } from './$types';

/**
 * Loads whether the help assistant is available for the user. Without the permission no request is
 * made. Any failure hides the assistant (fail closed), since it is optional.
 */
export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	if (!hasPermission(user, Permissions.Assistant.Use)) {
		return { assistantAvailable: false };
	}

	try {
		const { data, response } = await createApiClient(fetch, url.origin).GET(
			'/api/v1/assistant/status'
		);
		return { assistantAvailable: response.ok && data?.isAvailable === true };
	} catch {
		return { assistantAvailable: false };
	}
};
