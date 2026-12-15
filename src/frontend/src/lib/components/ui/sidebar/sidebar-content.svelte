<script lang="ts">
	import type { HTMLAttributes } from 'svelte/elements';
	import { cn, type WithElementRef } from '#lib/utils/index.ts';

	let {
		ref = $bindable(null),
		class: className,
		children,
		...restProps
	}: WithElementRef<HTMLAttributes<HTMLElement>> = $props();
</script>

<!--
	Project divergence from upstream: the collapsed icon rail scrolls vertically
	(upstream clips it with overflow-hidden, hiding nav icons on short viewports).
	The scrollbar is hidden there because a classic scrollbar gutter would eat
	most of the narrow rail and clip the icons it is meant to reveal. Instead, the
	bottom 1.5rem fades out as a cue that more icons sit below. The matching
	1.5rem of bottom padding keeps the last icon clear of the fade once scrolled
	to the end, and is empty space when the rail does not overflow, so the fade
	only ever shows on icons that are actually cut off. The matching 1.5rem of
	scroll padding keeps a keyboard-focused icon above the fade too: focus
	scrolls an item only as far as the scrollport edge, which padding alone
	does not move.
-->
<div
	bind:this={ref}
	data-slot="sidebar-content"
	data-sidebar="content"
	class={cn(
		'flex min-h-0 flex-1 flex-col gap-2 overflow-auto group-data-[collapsible=icon]:scroll-pb-6 group-data-[collapsible=icon]:[scrollbar-width:none] group-data-[collapsible=icon]:overflow-x-hidden group-data-[collapsible=icon]:[mask-image:linear-gradient(to_bottom,black_calc(100%-1.5rem),transparent)] group-data-[collapsible=icon]:pb-6',
		className
	)}
	{...restProps}
>
	{@render children?.()}
</div>
