import { browser } from '$app/environment';

/** navigator.platform is deprecated and typed as always present, but browsers may drop it. */
function getLegacyPlatform(): string {
	return typeof navigator.platform === 'string' ? navigator.platform : '';
}

/** Prefers navigator.userAgentData.platform (modern Chromium), else the legacy platform. */
function getPlatform(legacyPlatform: string): string {
	if ('userAgentData' in navigator && navigator.userAgentData) {
		return (navigator.userAgentData as { platform?: string }).platform ?? '';
	}
	return legacyPlatform;
}

/**
 * Detect if the user is on a Mac/iOS device.
 * Uses navigator.userAgentData.platform when available (modern browsers),
 * with navigator.platform fallback (deprecated but more widely supported).
 */
function detectMac(): boolean {
	if (!browser) return false;
	const legacyPlatform = getLegacyPlatform();
	return (
		/mac/i.test(getPlatform(legacyPlatform)) ||
		/iPhone|iPad|iPod/.test(legacyPlatform) ||
		// Fallback for iPad with desktop mode (reports MacIntel but has touch)
		(legacyPlatform === 'MacIntel' && navigator.maxTouchPoints > 1)
	);
}

export const IS_MAC = detectMac();
