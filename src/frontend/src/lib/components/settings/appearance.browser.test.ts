import { afterEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { userEvent } from 'vitest/browser';
import {
	getPalette,
	getTheme,
	initTheme,
	palettes,
	setPalette,
	setTheme,
	toggleTheme
} from '#lib/state/theme.svelte.ts';
import AppearanceCard from './AppearanceCard.svelte';
import '../../../styles/index.css';

afterEach(() => {
	vi.restoreAllMocks();
	localStorage.removeItem('theme');
	localStorage.removeItem('palette');
	initTheme()?.();
});

describe('Appearance', () => {
	it('switches palettes independently of mode with the keyboard', async () => {
		const screen = await render(AppearanceCard);
		await expect.element(screen.getByRole('radio', { name: 'Ink & Iris' })).toBeChecked();
		await screen.getByRole('radio', { name: 'Dark' }).click();
		await screen.getByRole('radio', { name: 'Pine & Linen' }).click();
		await userEvent.keyboard('{ArrowRight}');
		expect(getPalette()).toBe('lagoon');
		expect(localStorage.getItem('palette')).toBe('lagoon');
		expect(document.documentElement.dataset.palette).toBe('lagoon');
		expect(document.documentElement.classList.contains('dark')).toBe(true);
		toggleTheme();
		expect(getPalette()).toBe('lagoon');
		await expect.element(screen.getByRole('radio', { name: 'Light' })).toBeChecked();
		await screen.getByRole('radio', { name: 'System' }).click();
		expect(getTheme()).toBe('system');
	});

	it('restores saved preferences and falls back safely for unknown values', () => {
		localStorage.setItem('palette', 'pine');
		localStorage.setItem('theme', 'dark');
		initTheme()?.();
		expect(getPalette()).toBe('pine');
		expect(getTheme()).toBe('dark');
		localStorage.setItem('palette', 'unknown');
		localStorage.setItem('theme', 'unknown');
		initTheme()?.();
		expect(getPalette()).toBe('iris');
		expect(getTheme()).toBe('system');
	});

	it('still applies changes when storage is disabled', () => {
		const blocked = () => {
			throw new DOMException('Blocked', 'SecurityError');
		};
		vi.spyOn(Storage.prototype, 'getItem').mockImplementation(blocked);
		vi.spyOn(Storage.prototype, 'setItem').mockImplementation(blocked);
		initTheme()?.();
		setPalette('lagoon');
		setTheme('dark');
		expect(document.documentElement.dataset.palette).toBe('lagoon');
		expect(document.documentElement.classList.contains('dark')).toBe(true);
	});

	it('keeps preview colors independent of the selected palette', async () => {
		await render(AppearanceCard);
		for (const mode of ['light', 'dark'] as const) {
			setTheme(mode);
			const previews = Array.from(document.querySelectorAll<HTMLElement>('span[data-palette]'));
			const colors = previews.map((node) => getComputedStyle(node).getPropertyValue('--primary'));
			expect(new Set(colors).size).toBe(palettes.length);
			for (const [index, palette] of palettes.entries()) {
				setPalette(palette);
				expect(getComputedStyle(document.documentElement).getPropertyValue('--primary')).toBe(
					colors[index]
				);
			}
		}
	});
});

// Resolve the actual CSS custom properties (including inherited aliases) in Chromium.
function luminance(token: string) {
	const probe = document.createElement('span');
	probe.style.color = `hsl(var(--${token}))`;
	document.body.append(probe);
	const color = getComputedStyle(probe).color;
	probe.remove();
	const channels = color.match(/\d+/g)?.map((channel) => {
		const value = Number(channel) / 255;
		return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
	});
	if (channels?.length !== 3) throw new Error(`Unexpected color for ${token}: ${color}`);
	const [red = 0, green = 0, blue = 0] = channels;
	return 0.2126 * red + 0.7152 * green + 0.0722 * blue;
}

describe.each(palettes)('%s contrast', (palette) => {
	it.each(['light', 'dark'] as const)('keeps text and controls legible in %s mode', (mode) => {
		setPalette(palette);
		setTheme(mode);
		function check(text: string, surface: string, minimum = 4.5) {
			const a = luminance(text);
			const b = luminance(surface);
			const ratio = (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
			expect(ratio, `${text} on ${surface}`).toBeGreaterThanOrEqual(minimum);
		}
		for (const surface of ['card', 'background', 'muted', 'accent']) {
			for (const text of [
				'foreground',
				'muted-foreground',
				'primary',
				'success',
				'warning',
				'destructive'
			]) {
				check(text, surface);
			}
			check('input', surface, 3);
			check('ring', surface, 3);
		}
		for (const fill of ['primary', 'destructive', 'warning', 'success', 'sidebar-accent']) {
			check(`${fill}-foreground`, fill);
		}
	});
});
