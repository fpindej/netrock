import { describe, expect, it } from 'vitest';
import { badgeVariants } from './badge.svelte';

// Contract for the project's successSoft badge: a tinted pill whose text meets AA contrast,
// which plain text-success on the tint does not in the light theme.

function classesOf(className: string): string[] {
	return className.split(/\s+/).filter(Boolean);
}

describe('badgeVariants successSoft', () => {
	it('tints the background and mixes the text toward the foreground', () => {
		const classes = classesOf(badgeVariants({ variant: 'successSoft' }));

		expect(classes).toContain('bg-success/10');
		expect(classes).toContain(
			'text-[color:color-mix(in_oklab,hsl(var(--success))_70%,hsl(var(--foreground)))]'
		);
		expect(classes).not.toContain('text-success');
	});

	it('uses the light success foreground in the dark theme', () => {
		expect(classesOf(badgeVariants({ variant: 'successSoft' }))).toContain(
			'dark:text-success-foreground'
		);
	});

	it('keeps the base badge size', () => {
		expect(classesOf(badgeVariants({ variant: 'successSoft' }))).toContain('text-xs');
	});
});
