import { getAssistantAvailability } from '#lib/components/assistant';
import type { PageServerLoad } from './$types';

/** Loads whether the help assistant is available for the user (fail closed, no request without the permission). */
export const load: PageServerLoad = async ({ fetch, url, parent }) => {
	const { user } = await parent();
	return { assistantAvailable: await getAssistantAvailability(fetch, url.origin, user) };
};
