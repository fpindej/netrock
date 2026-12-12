import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import Alert from './alert.svelte';

// Contracts for the project's additions to the shadcn-svelte alert: a role prop and a success
// variant. They guard against a regeneration silently dropping them.

describe('Alert', () => {
	it('announces as an alert by default', () => {
		const { body } = render(Alert);

		expect(body).toContain('role="alert"');
	});

	it('takes a quieter role for a notice that must not interrupt', () => {
		expect(render(Alert, { props: { role: 'status' } }).body).toContain('role="status"');
		expect(render(Alert, { props: { role: 'note' } }).body).toContain('role="note"');
	});

	it('has a success variant that keeps the text in the foreground color', () => {
		const { body } = render(Alert, { props: { variant: 'success' } });

		expect(body).toContain('bg-success/10');
		expect(body).toContain('text-foreground');
		expect(body).toContain('dark:[&amp;>svg]:text-success-foreground');
	});
});
