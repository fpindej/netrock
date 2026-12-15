<script lang="ts">
	import { cn, type RoleDropTarget } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		/** The "New level here" place between two levels. */
		target: RoleDropTarget;
		/** Whether the pointer is over it. */
		active: boolean;
	}

	let { target, active }: Props = $props();
</script>

<!-- A "New level here" place between two levels while a role is dragged. Pointer only: screen
     readers hear the drag through the ladder's live region, and keyboard users move roles with
     Move. The row has no height, so the ladder never shifts when the places appear: the label
     floats over the spacing above the row, and its drop band covers that spacing, rail included,
     reaching only a few pixels into the cards around it (never their drag handles). A "Join this
     level" label it overlaps sits above it (see `RoleDropZone`). The line between the levels shows
     only while the pointer is over the place: a hairline in the middle of the spacing between
     the levels, which should leave it clear of the "Join this level" outlines on either side, and
     short of their ends, so the two read apart. -->
<li aria-hidden="true" class="relative z-10 h-0">
	<div
		data-role-drop={target.index}
		class="absolute inset-x-0 -top-5 flex h-6 items-center ps-8 sm:ps-11"
	>
		<div class="relative flex min-w-0 flex-1 items-center justify-center">
			{#if active}
				<!-- A hairline in the middle of the spacing, short of the ends, so it stays clear of
				     the neighbouring levels' outlines. No translate: it stays on a whole pixel. -->
				<span class="absolute inset-x-6 top-1/2 h-px rounded-full bg-primary"></span>
			{/if}
			<span
				class={cn(
					'relative truncate rounded-full border border-dashed border-primary bg-background px-2 py-0.5 text-xs font-semibold text-primary motion-safe:transition-colors',
					active && 'border-solid bg-primary text-primary-foreground'
				)}
			>
				{m.admin_roles_placementNewLevel()}
			</span>
		</div>
	</div>
</li>
