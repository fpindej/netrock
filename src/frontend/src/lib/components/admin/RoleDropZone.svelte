<script lang="ts">
	import type { Snippet } from 'svelte';
	import { cn, type RoleDropTarget } from '#lib/utils/index.ts';

	interface Props {
		/** The place a dragged role joins when dropped here; without it the zone is plain. */
		target?: RoleDropTarget;
		/** Whether the pointer is over it. */
		active?: boolean;
		/** The highlight's label, such as "Join this level". */
		label: string;
		children: Snippet;
	}

	let { target, active = false, label, children }: Props = $props();
</script>

<!-- Highlights a level a dragged role can join. The outline and the label float over the level, so
     the ladder does not shift when a drag starts. The label is pointer only, like the drop lines.
     The drop area covers what is drawn: a transparent pseudo-element reaches the offset outline,
     and the label, a child of the zone, takes the drop too. The label sits above the "New level
     here" band that overlaps the top of the level (see `RoleDropGap`), so pointing at it joins. -->
<div
	data-role-drop={target?.index}
	class={cn(
		'relative rounded-xl',
		target &&
			"bg-primary/5 outline-2 outline-offset-4 outline-primary/60 outline-dashed before:absolute before:-inset-1.5 before:rounded-[inherit] before:content-[''] motion-safe:transition-colors",
		target && active && 'bg-primary/15 outline-primary outline-solid'
	)}
>
	{@render children()}
	{#if target}
		<span
			aria-hidden="true"
			class="absolute end-3 -top-3 z-20 rounded-full border border-primary bg-background px-2 py-0.5 text-xs font-semibold text-primary"
		>
			{label}
		</span>
	{/if}
</div>
