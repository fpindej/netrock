import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { buttonClassesFor } from '../../../../test-utils';
import OpenDialog from './test-fixtures/OpenDialog.svelte';

// Class contracts for the project's divergences from upstream shadcn-svelte. They guard
// against a component regeneration silently dropping them.

describe('DialogContent close button', () => {
	it('is a 44px touch target', () => {
		const classes = buttonClassesFor(render(OpenDialog).body, 'Close');

		expect(classes).toContain('size-11');
		expect(classes).not.toContain('h-8');
		expect(classes).not.toContain('w-8');
	});

	it('keeps the icon centre where the 32px button put it and centres the icon', () => {
		const classes = buttonClassesFor(render(OpenDialog).body, 'Close');

		// 6px inset + 22px half width = the former 12px inset + 16px half width
		expect(classes).toEqual(
			expect.arrayContaining([
				'absolute',
				'end-1.5',
				'top-1.5',
				'flex',
				'items-center',
				'justify-center'
			])
		);
	});
});
