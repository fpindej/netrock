import { redirect } from '@sveltejs/kit';
import { routes } from '#lib/config';
import type { PageServerLoad } from './$types';

// Bookmarks from before workspace isolation must never choose a membership on the user's behalf.
export const load: PageServerLoad = () => {
	throw redirect(303, `/${routes.dashboard}`);
};
