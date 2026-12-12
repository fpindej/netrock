import { describe, expect, it } from 'vitest';
import { render } from 'svelte/server';
import Sidebar from './sidebar.svelte';
import SidebarContent from './sidebar-content.svelte';
import { sidebarMenuButtonVariants } from './sidebar-menu-button.svelte';

// Class contracts for the project's divergences from upstream shadcn-svelte.
// They guard against a component regeneration silently dropping them; the
// rendered sizes themselves were verified in a real browser.

function classesOf(className: string): string[] {
	return className.split(/\s+/).filter(Boolean);
}

describe('sidebarMenuButtonVariants', () => {
	it('keeps the compact row height for a fine pointer', () => {
		expect(classesOf(sidebarMenuButtonVariants())).toContain('h-8');
	});

	it('grows rows to the 44px touch target on a coarse pointer and in the mobile sheet', () => {
		const classes = classesOf(sidebarMenuButtonVariants());

		expect(classes).toContain('pointer-coarse:min-h-11');
		expect(classes).toContain('in-data-[mobile=true]:min-h-11');
	});

	it('uses a 44px square with a centered icon in the collapsed rail on a coarse pointer', () => {
		const classes = classesOf(sidebarMenuButtonVariants());

		expect(classes).toContain('group-data-[collapsible=icon]:size-8!');
		expect(classes).toContain('group-data-[collapsible=icon]:pointer-coarse:size-11!');
		expect(classes).toContain('group-data-[collapsible=icon]:pointer-coarse:p-3.5!');
	});

	it('centers the large header button in the collapsed rail on a coarse pointer', () => {
		const classes = classesOf(sidebarMenuButtonVariants({ size: 'lg' }));

		expect(classes).toContain('group-data-[collapsible=icon]:pointer-coarse:p-1.5!');
		expect(classes).not.toContain('group-data-[collapsible=icon]:pointer-coarse:p-3.5!');
	});
});

describe('SidebarContent', () => {
	it('scrolls vertically in the collapsed rail instead of clipping its items', () => {
		const { body } = render(SidebarContent);

		expect(body).toContain('group-data-[collapsible=icon]:overflow-x-hidden');
		expect(body).toContain('group-data-[collapsible=icon]:[scrollbar-width:none]');
		expect(body).not.toContain('group-data-[collapsible=icon]:overflow-hidden');
	});

	it('fades the bottom edge of the collapsed rail as a cue that more icons are below', () => {
		const { body } = render(SidebarContent);

		expect(body).toContain(
			'group-data-[collapsible=icon]:[mask-image:linear-gradient(to_bottom,black_calc(100%-1.5rem),transparent)]'
		);
		expect(body).toContain('group-data-[collapsible=icon]:pb-6');
	});

	it('keeps a keyboard-focused icon above the fade with matching scroll padding', () => {
		const { body } = render(SidebarContent);

		expect(body).toContain('group-data-[collapsible=icon]:scroll-pb-6');
	});
});

describe('Sidebar', () => {
	function renderCollapsed(side: 'left' | 'right' = 'left') {
		const sidebarState = { isMobile: false, state: 'collapsed' };
		return render(Sidebar, {
			props: { collapsible: 'icon', side },
			context: new Map([[Symbol.for('scn-sidebar'), sidebarState]])
		}).body;
	}

	it('widens the collapsed icon rail on a coarse pointer so 44px buttons fit', () => {
		const body = renderCollapsed();

		expect(body).toContain('pointer-coarse:[--sidebar-width-icon:3.75rem]');
		expect(body).toContain('data-collapsible="icon"');
	});

	it('adds the start safe-area inset to the icon rail instead of taking it out of it', () => {
		const body = renderCollapsed();
		const railWidth =
			'group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+env(safe-area-inset-left,0px))]';

		expect(body).toContain('ps-[env(safe-area-inset-left,0px)]');
		// Both the gap and the fixed container carry the widened rail width.
		expect(body.split(railWidth)).toHaveLength(3);
		expect(body).not.toContain('group-data-[collapsible=icon]:w-(--sidebar-width-icon)');
	});

	it('uses the end safe-area inset for a right-side sidebar', () => {
		const body = renderCollapsed('right');

		expect(body).toContain('pe-[env(safe-area-inset-right,0px)]');
		expect(body).toContain(
			'group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+env(safe-area-inset-right,0px))]'
		);
		expect(body).not.toContain('safe-area-inset-left');
	});
});
