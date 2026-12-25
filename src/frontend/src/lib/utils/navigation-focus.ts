import type { AfterNavigate } from '$app/navigation';

export const MAIN_CONTENT_ID = 'main-content';

export function shouldFocusPage({
	type,
	from,
	to
}: Pick<AfterNavigate, 'type' | 'from' | 'to'>): boolean {
	if (type === 'enter' || !from || !to || to.url.hash) return false;
	return from.url.pathname !== to.url.pathname;
}

export function focusPage(): void {
	const main = document.getElementById(MAIN_CONTENT_ID);
	const target = main?.querySelector('h1') ?? main;
	if (!target) return;
	target.tabIndex = -1;
	target.focus({ preventScroll: true });
}
