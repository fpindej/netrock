import { expect, it } from 'vitest';
import { render } from 'svelte/server';
import TouchControls from './test-fixtures/TouchControls.svelte';
import CardTitle from './card/card-title.svelte';
import AlertTitle from './alert/alert-title.svelte';

it('keeps section headings one level below the page title', () => {
	expect(render(CardTitle).body).toContain('<h2');
	expect(render(AlertTitle).body).toContain('<h2');
});

it('preserves coarse pointer targets when regenerating shadcn controls', () => {
	const { body } = render(TouchControls);
	// Button, two input variants, two select controls, four menu rows and a command.
	expect(body.match(/pointer-coarse:min-h-11/g)).toHaveLength(10);
	expect(body).toContain('pointer-coarse:min-w-11');
});
