import { redirect } from '@sveltejs/kit';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ parent, params }) => {
	const { assistantAvailable } = await parent();
	if (!assistantAvailable) redirect(303, '/t/' + params.tenantId);
};
