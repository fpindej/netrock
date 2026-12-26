import { browser } from '$app/env';

type Theme = 'light' | 'dark' | 'system';

export const palettes = ['iris', 'pine', 'lagoon'] as const;
export type Palette = (typeof palettes)[number];
let palette = $state<Palette>('iris');

export function getPalette() {
	return palette;
}

export function setPalette(value: Palette) {
	if (!browser) return;
	palette = value;
	document.documentElement.dataset.palette = value;
	try {
		localStorage.setItem('palette', value);
	} catch {
		// Still apply the choice for this visit when storage is disabled.
	}
}

let theme = $state<Theme>('system');

export function getTheme() {
	return theme;
}

export function setTheme(newTheme: Theme) {
	theme = newTheme;
	if (browser) {
		try {
			localStorage.setItem('theme', newTheme);
		} catch {
			// Ignore write errors
		}
		applyTheme(newTheme);
	}
}

export function toggleTheme() {
	if (!browser) return;

	const current = getTheme();
	if (current === 'light') {
		setTheme('dark');
	} else if (current === 'dark') {
		setTheme('light');
	} else {
		// system
		if (window.matchMedia('(prefers-color-scheme: dark)').matches) {
			setTheme('light');
		} else {
			setTheme('dark');
		}
	}
}

function applyTheme(t: Theme) {
	if (!browser) return;

	const root = document.documentElement;
	const isDark =
		t === 'dark' || (t === 'system' && window.matchMedia('(prefers-color-scheme: dark)').matches);

	if (isDark) {
		root.classList.add('dark');
	} else {
		root.classList.remove('dark');
	}
}

export function initTheme() {
	if (!browser) return;

	try {
		const savedPalette = localStorage.getItem('palette');
		palette = palettes.find((id) => id === savedPalette) ?? 'iris';
		const saved = localStorage.getItem('theme');
		if (saved === 'light' || saved === 'dark' || saved === 'system') {
			theme = saved;
		} else {
			theme = 'system';
		}
	} catch {
		theme = 'system';
		palette = 'iris';
	}
	document.documentElement.dataset.palette = palette;
	applyTheme(theme);

	const mediaQuery = window.matchMedia('(prefers-color-scheme: dark)');
	const handleChange = () => {
		if (theme === 'system') {
			applyTheme('system');
		}
	};

	mediaQuery.addEventListener('change', handleChange);

	return () => {
		mediaQuery.removeEventListener('change', handleChange);
	};
}
