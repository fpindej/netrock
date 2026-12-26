import { describe, it, expect } from 'vitest';
import { page } from 'vitest/browser';
import { render } from 'vitest-browser-svelte';
import { createRawSnippet } from 'svelte';
import WorkspaceGrid from './WorkspaceGrid.svelte';
import '../../../styles/index.css';

function panel(name: string, height = 50) {
	return createRawSnippet(() => ({
		render: () => `<div style="height:${height}px">${name}</div>`
	}));
}
async function measure(width: number) {
	await page.viewport(width, 900);
	const screen = await render(WorkspaceGrid, {
		header: panel('Header'),
		primary: panel('Appearance'),
		secondary: panel('Security', 240),
		belowPrimary: panel('Activity'),
		belowSecondary: panel('Deletion')
	});
	const box = (label: string) => screen.getByText(label).element().getBoundingClientRect();
	return {
		heading: box('Header'),
		left: box('Appearance'),
		right: box('Security'),
		history: box('Activity'),
		footer: box('Deletion')
	};
}
describe('Workspace grid', () => {
	it.each([1024, 2560])(
		'keeps two equal columns with the final action below security at %i px',
		async (width) => {
			const { heading, left, right, history, footer } = await measure(width);
			expect(heading.left).toBe(left.left);
			expect(heading.right).toBe(right.right);
			expect(left.top).toBe(right.top);
			expect(left.width).toBeCloseTo(right.width, 0);
			expect(history.left).toBe(left.left);
			expect(history.top - left.bottom).toBeCloseTo(right.left - left.right, 0);
			expect(footer.top).toBeGreaterThan(right.bottom);
			expect(footer.left).toBe(right.left);
			expect(footer.width).toBe(right.width);
			expect(heading.width).toBeLessThanOrEqual(1600);
		}
	);
	it('keeps history after security and deletion last on phones', async () => {
		const { heading, left, right, history, footer } = await measure(375);
		expect(left.top).toBeGreaterThan(heading.bottom);
		expect(right.top).toBeGreaterThan(left.bottom);
		expect(history.top).toBeGreaterThan(right.bottom);
		expect(footer.top).toBeGreaterThan(history.bottom);
		expect(footer.width).toBe(left.width);
	});
});
