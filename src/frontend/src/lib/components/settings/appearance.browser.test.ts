import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { render } from 'vitest-browser-svelte';
import { cdp, userEvent } from 'vitest/browser';
import {
	getPalette,
	getTheme,
	initTheme,
	setPalette,
	setTheme,
	toggleTheme
} from '#lib/state/theme.svelte.ts';
import { defaultPalette, hasPaletteChoice, paletteIds, palettes } from '#lib/config/palettes.ts';
import { Badge } from '#lib/components/ui/badge';
import { Button } from '#lib/components/ui/button';
import AppearanceCard from './AppearanceCard.svelte';
import '../../../styles/index.css';

const alternate = paletteIds.at(-1) ?? defaultPalette;

beforeEach(() => initTheme());

afterEach(() => {
	vi.restoreAllMocks();
	localStorage.removeItem('theme');
	localStorage.removeItem('palette');
	initTheme()?.();
});

describe('Appearance', () => {
	it.each(['no-preference', 'reduce'])(
		'keeps the mode highlight aligned after rapid changes (%s)',
		async (motion) => {
			await cdp().send('Emulation.setEmulatedMedia', {
				features: [{ name: 'prefers-reduced-motion', value: motion }]
			});
			try {
				const screen = await render(AppearanceCard);
				const light = screen.getByRole('radio', { name: 'Light' });
				const track = light.element().closest('fieldset')!;
				const highlight = track.querySelector('span[aria-hidden]')!;
				// Restoring the saved mode on mount must not slide the highlight.
				expect(getComputedStyle(highlight).transitionDuration).toBe('0s');
				await light.click();
				const style = getComputedStyle(highlight);
				if (motion === 'reduce') expect(style.transitionDuration).toBe('0s');
				else {
					expect(style.transitionTimingFunction).toContain('linear(');
					expect(style.transitionDuration).toBe('0.32s');
				}
				await userEvent.keyboard('{ArrowRight}{ArrowRight}{ArrowLeft}');
				const dark = screen.getByRole('radio', { name: 'Dark' });
				await expect.element(dark).toHaveFocus();
				await expect.element(dark).toBeChecked();
				if (motion === 'reduce') expect(highlight.getAnimations()).toHaveLength(0);
				await Promise.all(highlight.getAnimations().map((animation) => animation.finished));
				const target = dark.element().getBoundingClientRect();
				const rect = highlight.getBoundingClientRect();
				expect(Math.abs(rect.left - target.left)).toBeLessThan(1);
				expect(Math.abs(rect.width - target.width)).toBeLessThan(1);
			} finally {
				await cdp().send('Emulation.setEmulatedMedia', { features: [] });
			}
		}
	);

	it('keeps the active mode inside a right-to-left track', async () => {
		const screen = await render(AppearanceCard);
		const system = screen.getByRole('radio', { name: 'System' }).element();
		const track = system.closest('fieldset')!;
		track.dir = 'rtl';
		const highlight = track.querySelector('span[aria-hidden]')!;
		expect(
			Math.abs(highlight.getBoundingClientRect().left - system.getBoundingClientRect().left)
		).toBeLessThan(1);
	});

	it.runIf(hasPaletteChoice)(
		'switches palettes independently of mode with the keyboard',
		async () => {
			const screen = await render(AppearanceCard);
			await expect.element(screen.getByRole('radio', { name: palettes[0].label() })).toBeChecked();
			await screen.getByRole('radio', { name: 'Dark' }).click();
			await screen.getByRole('radio', { name: palettes[0].label() }).click();
			await userEvent.keyboard('{ArrowRight}');
			expect(getPalette()).toBe(paletteIds.at(1));
			expect(localStorage.getItem('palette')).toBe(paletteIds.at(1));
			expect(document.documentElement.dataset.palette).toBe(paletteIds.at(1));
			expect(document.documentElement.classList.contains('dark')).toBe(true);
			toggleTheme();
			expect(getPalette()).toBe(paletteIds.at(1));
			await expect.element(screen.getByRole('radio', { name: 'Light' })).toBeChecked();
			await screen.getByRole('radio', { name: 'System' }).click();
			expect(getTheme()).toBe('system');
		}
	);

	it('restores saved preferences and falls back safely for unknown values', () => {
		localStorage.setItem('palette', alternate);
		localStorage.setItem('theme', 'dark');
		initTheme()?.();
		expect(getPalette()).toBe(alternate);
		expect(getTheme()).toBe('dark');
		localStorage.setItem('palette', 'unknown');
		localStorage.setItem('theme', 'unknown');
		initTheme()?.();
		expect(getPalette()).toBe(defaultPalette);
		expect(getTheme()).toBe('system');
	});

	it('still applies changes when storage is disabled', () => {
		const blocked = () => {
			throw new DOMException('Blocked', 'SecurityError');
		};
		vi.spyOn(Storage.prototype, 'getItem').mockImplementation(blocked);
		vi.spyOn(Storage.prototype, 'setItem').mockImplementation(blocked);
		initTheme()?.();
		setPalette(alternate);
		setTheme('dark');
		expect(document.documentElement.dataset.palette).toBe(alternate);
		expect(document.documentElement.classList.contains('dark')).toBe(true);
	});

	it('follows changes and resets from another tab without writing them back', () => {
		localStorage.setItem('palette', alternate);
		localStorage.setItem('theme', 'dark');
		const write = vi.spyOn(Storage.prototype, 'setItem');
		function notify(key: string | null) {
			window.dispatchEvent(new StorageEvent('storage', { key, storageArea: localStorage }));
		}
		notify('palette');
		notify('theme');
		expect(getPalette()).toBe(alternate);
		expect(getTheme()).toBe('dark');
		localStorage.removeItem('palette');
		localStorage.removeItem('theme');
		notify(null);
		expect(getPalette()).toBe(defaultPalette);
		expect(getTheme()).toBe('system');
		expect(write).not.toHaveBeenCalled();
	});

	it('keeps preview colors independent of the selected palette', async () => {
		await render(AppearanceCard);
		for (const mode of ['light', 'dark'] as const) {
			setTheme(mode);
			const previews = Array.from(document.querySelectorAll<HTMLElement>('span[data-palette]'));
			if (paletteIds.length === 1) {
				expect(previews).toHaveLength(0);
				continue;
			}
			const colors = previews.map((node) => getComputedStyle(node).getPropertyValue('--primary'));
			expect(new Set(colors).size).toBe(palettes.length);
			for (const [index, palette] of paletteIds.entries()) {
				setPalette(palette);
				expect(getComputedStyle(document.documentElement).getPropertyValue('--primary')).toBe(
					colors[index]
				);
			}
		}
	});
});

// Composite translucent Tailwind colors in Chromium, including color-mix() hover states.
function luminance(...layers: string[]) {
	const ctx = document.createElement('canvas').getContext('2d');
	if (!ctx) throw new Error('Canvas unavailable');
	for (const color of layers) {
		expect(CSS.supports('color', color)).toBe(true);
		ctx.fillStyle = color;
		ctx.fillRect(0, 0, 1, 1);
	}
	const pixel = ctx.getImageData(0, 0, 1, 1).data;
	function linear(channel: number) {
		const value = channel / 255;
		return value <= 0.04045 ? value / 12.92 : ((value + 0.055) / 1.055) ** 2.4;
	}
	return (
		0.2126 * linear(pixel[0] ?? 0) + 0.7152 * linear(pixel[1] ?? 0) + 0.0722 * linear(pixel[2] ?? 0)
	);
}

function token(name: string) {
	const value = getComputedStyle(document.documentElement).getPropertyValue(`--${name}`);
	expect(value, name).not.toBe('');
	return `hsl(${value})`;
}

function contrast(a: number, b: number) {
	return (Math.max(a, b) + 0.05) / (Math.min(a, b) + 0.05);
}

describe.each(paletteIds)('%s contrast', (palette) => {
	it.each(['light', 'dark'] as const)('keeps text and controls legible in %s mode', (mode) => {
		setPalette(palette);
		setTheme(mode);
		function check(text: string, surface: string, minimum = 4.5) {
			const a = luminance(token(text));
			const b = luminance(token(surface));
			const ratio = contrast(a, b);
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
		// Sidebar: the current item's label and accent icon stay legible on its fill, and the fill
		// reads as selected: stronger than the hover tint (--muted), softer than a hairline.
		check('sidebar-foreground', 'sidebar-accent');
		check('primary', 'sidebar-accent', 3);
		const canvas = luminance(token('sidebar-background'));
		const fill = contrast(luminance(token('sidebar-accent')), canvas);
		expect(fill, 'current item fill against hover tint').toBeGreaterThan(
			contrast(luminance(token('muted')), canvas)
		);
		expect(fill, 'current item fill against hairline').toBeLessThan(
			contrast(luminance(token('border')), canvas)
		);
	});

	it.each(['light', 'dark'] as const)(
		'checks rendered hover, focus and status colors in %s mode',
		async (mode) => {
			setPalette(palette);
			setTheme(mode);
			const card = token('card');
			const badge = await render(Badge, { variant: 'successSoft' });
			const button = await render(Button, { class: 'transition-none' });
			const action = button.getByRole('button');
			await userEvent.tab();
			await expect.element(action).toHaveFocus();
			const focus = getComputedStyle(action.element());
			expect(focus.boxShadow).not.toBe('none');
			expect(
				contrast(luminance(card, focus.getPropertyValue('--tw-ring-color')), luminance(card))
			).toBeGreaterThanOrEqual(3);
			await action.hover();
			expect(action.element().matches(':hover')).toBe(true);
			for (const element of [action.element(), badge.container.firstElementChild]) {
				if (!element) throw new Error('Missing component');
				const style = getComputedStyle(element);
				const background = luminance(card, style.backgroundColor);
				expect(
					contrast(luminance(card, style.backgroundColor, style.color), background)
				).toBeGreaterThanOrEqual(4.5);
			}
		}
	);
});
