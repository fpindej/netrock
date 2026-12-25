const FLEXIBLE_MIN_WIDTH = 300;

/** Picks the native Turnstile size that fits the available width (`compact` is 150px wide). */
export function getTurnstileSize(availableWidth: number): 'flexible' | 'compact' {
	return availableWidth < FLEXIBLE_MIN_WIDTH ? 'compact' : 'flexible';
}
