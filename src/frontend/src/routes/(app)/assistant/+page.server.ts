import { redirect } from '@sveltejs/kit';
import { routes } from '#lib/config';
import type { PageServerLoad } from './$types';

export const load: PageServerLoad = async ({ parent }) => {
	const { assistantAvailable } = await parent();
	if (!assistantAvailable) throw redirect(303, `/${routes.dashboard}`);
};
