import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import { buttonClassesFor } from '../../../test-utils';
import ContentHeader from './ContentHeader.svelte';

describe('ContentHeader', () => {
	it('renders the sidebar toggle as a 44px square on every pointer', () => {
		const sidebarState = { isMobile: false, state: 'expanded' };
		const { body } = render(ContentHeader, {
			context: new Map([[Symbol.for('scn-sidebar'), sidebarState]])
		});
		const classes = buttonClassesFor(body, 'Toggle Sidebar');

		expect(classes).toContain('size-11');
		expect(classes).not.toContain('size-7');
	});
});
