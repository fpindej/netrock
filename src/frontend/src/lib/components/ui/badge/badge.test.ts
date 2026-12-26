import { describe, expect, it } from 'vitest';
import { badgeVariants } from './badge.svelte';

function classesOf(className: string): string[] {
	return className.split(/\s+/).filter(Boolean);
}

describe('badgeVariants successSoft', () => {
	it('uses the status text token on a tinted surface in both modes', () => {
		const classes = classesOf(badgeVariants({ variant: 'successSoft' }));
		expect(classes).toContain('bg-success/10');
		expect(classes).toContain('text-success');
	});

	it('keeps the base badge size', () => {
		expect(classesOf(badgeVariants({ variant: 'successSoft' }))).toContain('text-xs');
	});
});
