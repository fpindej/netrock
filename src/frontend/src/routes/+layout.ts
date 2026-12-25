import { browser } from '$app/env';
import { setLocale, toLocale, baseLocale } from '#lib/paraglide/runtime';
import type { LayoutLoad } from './$types';

export const load: LayoutLoad = async ({ data }) => {
	if (browser) {
		await setLocale(toLocale(data.locale) ?? baseLocale, { reload: false });
	}
	return data;
};
