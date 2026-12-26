import { browser } from '$app/env';
import { defaultPalette, paletteIds, type Palette } from '#lib/config/palettes.ts';

type Theme = 'light' | 'dark' | 'system';
type Preference = 'theme' | 'palette';

let theme = $state<Theme>('system');
let palette = $state<Palette>(defaultPalette);

export function getTheme() {
	return theme;
}

export function getPalette() {
	return palette;
}

function applyMode() {
	const dark =
		theme === 'dark' ||
		(theme === 'system' && window.matchMedia('(prefers-color-scheme: dark)').matches);
	document.documentElement.classList.toggle('dark', dark);
}

function apply(key: Preference, value: string | null) {
	if (key === 'palette') {
		palette = paletteIds.find((id) => id === value) ?? defaultPalette;
		document.documentElement.dataset.palette = palette;
	} else {
		theme = value === 'light' || value === 'dark' ? value : 'system';
		applyMode();
	}
}

function restore(key: Preference) {
	let value = null;
	try {
		value = localStorage.getItem(key);
	} catch {
		// Storage can be blocked even for reads.
	}
	apply(key, value);
}

function save(key: Preference, value: string) {
	if (!browser) return;
	apply(key, value);
	try {
		localStorage.setItem(key, value);
	} catch {
		// Keep the choice for this visit.
	}
}

export function setPalette(value: Palette) {
	save('palette', value);
}

export function setTheme(value: Theme) {
	save('theme', value);
}

export function toggleTheme() {
	if (browser) setTheme(document.documentElement.classList.contains('dark') ? 'light' : 'dark');
}

export function initTheme() {
	if (!browser) return;

	restore('theme');
	restore('palette');

	const media = window.matchMedia('(prefers-color-scheme: dark)');
	function onSystemChange() {
		if (theme === 'system') applyMode();
	}

	// Re-read the latest value without writing it back. A null key means another tab cleared storage.
	function onStorage(event: StorageEvent) {
		if (event.storageArea !== localStorage) return;
		if (event.key === null || event.key === 'theme') restore('theme');
		if (event.key === null || event.key === 'palette') restore('palette');
	}

	media.addEventListener('change', onSystemChange);
	window.addEventListener('storage', onStorage);
	return () => {
		media.removeEventListener('change', onSystemChange);
		window.removeEventListener('storage', onStorage);
	};
}
