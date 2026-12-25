import type { AfterNavigate } from '$app/navigation';

/** Id of the element that holds the page content, on every layout and on the error page. */
export const MAIN_CONTENT_ID = 'main-content';

/** Whether a finished navigation opened another page, without a hash target that owns the focus. */
export function shouldFocusPage({
	type,
	from,
	to
}: Pick<AfterNavigate, 'type' | 'from' | 'to'>): boolean {
	if (type === 'enter' || !from || !to || to.url.hash) return false;
	return from.url.pathname !== to.url.pathname;
}

/** Focuses the page heading, or the content container on pages without one. */
export function focusPage(): void {
	const main = document.getElementById(MAIN_CONTENT_ID);
	const target = main?.querySelector('h1') ?? main;
	if (!target) return;
	target.tabIndex = -1;
	target.focus({ preventScroll: true });
}
