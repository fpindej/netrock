import { browser } from '$app/env';
import { setLocale, toLocale, baseLocale } from '#lib/paraglide/runtime';
import type { LayoutLoad } from './$types';

export const load: LayoutLoad = async ({ data }) => {
	// Browser only: this load also runs on the server, where `setLocale` writes process-wide state
	// shared by all visitors. There, the hook's Paraglide middleware sets the locale per request.
	if (browser) {
		// Runs before hydration, so the page renders in the server's locale without a reload.
		await setLocale(toLocale(data.locale) ?? baseLocale, { reload: false });
	}
	return data;
};
