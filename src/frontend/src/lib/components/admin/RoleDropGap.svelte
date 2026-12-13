<script lang="ts">
	import { cn, type RoleDropTarget } from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
	import RoleLadderRow from './RoleLadderRow.svelte';

	interface Props {
		/** The "New level here" place between two levels. */
		target: RoleDropTarget;
		/** Whether the pointer is over it. */
		active: boolean;
	}

	let { target, active }: Props = $props();
</script>

<!-- A drop line between two levels while a role is dragged. Pointer only: screen readers hear the
     drag through the ladder's live region, and keyboard users move roles with Move. The whole row,
     rail and spacing included, takes the drop. -->
<RoleLadderRow decorative dropIndex={target.index} class="pb-3">
	<div
		class={cn(
			'flex min-h-9 items-center justify-center rounded-lg border-2 border-dashed border-primary/60 bg-primary/5 px-3 text-center text-xs font-semibold text-primary motion-safe:transition-colors',
			active && 'border-solid border-primary bg-primary/15'
		)}
	>
		{m.admin_roles_placementNewLevel()}
	</div>
</RoleLadderRow>
