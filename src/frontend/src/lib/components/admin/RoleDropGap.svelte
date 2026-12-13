<script lang="ts">
	import { cn, type RoleDropTarget } from '$lib/utils';
	import * as m from '$lib/paraglide/messages';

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
     only while the pointer is over the place, so it does not stack on the levels' outlines. -->
<li aria-hidden="true" class="relative z-10 h-0">
	<div
		data-role-drop={target.index}
		class="absolute inset-x-0 -top-5 flex h-6 items-center ps-8 sm:ps-11"
	>
		<div class="relative flex min-w-0 flex-1 items-center justify-center">
			{#if active}
				<span class="absolute inset-x-0 top-1/2 h-0.5 -translate-y-1/2 rounded-full bg-primary"
				></span>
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
