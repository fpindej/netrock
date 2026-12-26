import * as m from '#lib/paraglide/messages';

// The first entry is the default. Keep just one to lock the brand without locking light/dark mode.
export const palettes = [
	{ id: 'iris', label: m.settings_appearance_iris },
	{ id: 'pine', label: m.settings_appearance_pine },
	{ id: 'lagoon', label: m.settings_appearance_lagoon }
] as const;

export type Palette = (typeof palettes)[number]['id'];
export const defaultPalette: Palette = palettes[0].id;
export const paletteIds = palettes.map(({ id }) => id);
export const hasPaletteChoice = paletteIds.length > 1;
