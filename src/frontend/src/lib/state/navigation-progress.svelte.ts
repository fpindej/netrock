import { navigating } from '$app/state';

export const NAVIGATION_PROGRESS_DELAY_MS = 150;

export const navigationProgress = $state({ visible: false });

let timer: ReturnType<typeof setTimeout> | undefined;

export function stopNavigationProgress(): void {
	clearTimeout(timer);
	timer = undefined;
	navigationProgress.visible = false;
}

export function syncNavigationProgress(): void {
	if (navigating.type === null) {
		stopNavigationProgress();
		return;
	}
	timer ??= setTimeout(() => {
		navigationProgress.visible = true;
	}, NAVIGATION_PROGRESS_DELAY_MS);
}
