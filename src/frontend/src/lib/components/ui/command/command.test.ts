import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import OpenCommandDialog from './test-fixtures/OpenCommandDialog.svelte';

// Class contracts for the project's divergences from upstream shadcn-svelte. They guard
// against a component regeneration silently dropping them.

/** The classes of the first element carrying `attribute` in the rendered markup. */
function classesOf(body: string, attribute: string): string[] {
	const at = body.indexOf(attribute);
	expect(at, attribute).toBeGreaterThan(-1);
	const tag = body.slice(body.lastIndexOf('<', at), body.indexOf('>', at));
	return /class="([^"]*)"/.exec(tag)?.[1]?.split(/\s+/).filter(Boolean) ?? [];
}

describe('CommandDialog', () => {
	it('fits the 44px dialog close button inside the 48px search row', () => {
		const { body } = render(OpenCommandDialog);

		// 2px inset + 44px = 46px, inside the h-12 row
		expect(classesOf(body, 'role="dialog"')).toContain('**:data-dialog-close:top-0.5');
	});

	it('draws the close button focus ring inset so the clipped top edge keeps it whole', () => {
		const { body } = render(OpenCommandDialog);

		// overflow-hidden would clip an outer ring 2px from the top edge
		const classes = classesOf(body, 'role="dialog"');
		expect(classes).toContain('**:data-dialog-close:ring-offset-0');
		expect(classes).toContain('**:data-dialog-close:focus-visible:ring-inset');
	});

	it('reserves the close button width at the end of the search row', () => {
		const { body } = render(OpenCommandDialog);

		// 52px clears the 6px inset + 44px button
		expect(classesOf(body, 'data-command-root')).toContain(
			'**:data-[slot=command-input-wrapper]:pe-13'
		);
	});
});
