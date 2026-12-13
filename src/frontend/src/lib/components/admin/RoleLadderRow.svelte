<script lang="ts">
	import type { Snippet } from 'svelte';
	import { cn } from '$lib/utils';

	interface Props {
		/** The row element: `li` inside a ladder list, `div` for headers and the boundary. */
		element?: 'li' | 'div';
		/**
		 * How the rail line runs through the row: `full` from top to bottom, `end` from the top to
		 * the node (the last row of the ladder).
		 */
		rail?: 'full' | 'end';
		/** The node on the rail, aligned with the first line of the content. */
		node?: Snippet;
		/** Hides the row from assistive technology, for pointer-only rows such as drop lines. */
		decorative?: boolean;
		/** The option index a dragged role drops on anywhere in the row (see `RoleDropGap`). */
		dropIndex?: number;
		children: Snippet;
		class?: string;
	}

	let {
		element = 'li',
		rail = 'full',
		node,
		decorative = false,
		dropIndex,
		children,
		class: className
	}: Props = $props();
</script>

<!-- One row of the ladder: the rail with its node, then the content. Rows sit flush so the rail
     reads as one line; the spacing is bottom padding inside each row. -->
<svelte:element
	this={element}
	aria-hidden={decorative || undefined}
	data-role-drop={dropIndex}
	class={cn(
		'grid grid-cols-[1.5rem_minmax(0,1fr)] gap-x-2 pb-4 sm:grid-cols-[2rem_minmax(0,1fr)] sm:gap-x-3',
		className
	)}
>
	<div class="relative flex justify-center" aria-hidden="true">
		<span class={cn('absolute top-0 w-px bg-border', rail === 'full' ? '-bottom-4' : 'h-6')}></span>
		{#if node}
			<span class="relative mt-3 flex">{@render node()}</span>
		{/if}
	</div>
	<div class="min-w-0">
		{@render children()}
	</div>
</svelte:element>
