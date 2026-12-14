import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { buttonClassesFor } from '../../../../test-utils';
import OpenSheet from './test-fixtures/OpenSheet.svelte';

// Class contracts for the project's divergences from upstream shadcn-svelte. They guard
// against a component regeneration silently dropping them.

describe('SheetContent close button', () => {
	it('is a 44px touch target with the icon centred', () => {
		const classes = buttonClassesFor(render(OpenSheet).body, 'Close');

		expect(classes).toEqual(
			expect.arrayContaining(['size-11', 'flex', 'items-center', 'justify-center'])
		);
	});

	it('keeps the icon centre where the bare 16px icon put it', () => {
		const classes = buttonClassesFor(render(OpenSheet).body, 'Close');

		// 2px inset + 22px half width = the former 16px inset + 8px half width
		expect(classes).toEqual(expect.arrayContaining(['absolute', 'end-0.5', 'top-0.5']));
		expect(classes).not.toContain('end-4');
	});
});
