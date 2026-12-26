<script lang="ts">
	import { cn } from '#lib/utils';
	import type { Snippet } from 'svelte';
	interface Props {
		header: Snippet;
		primary: Snippet;
		secondary: Snippet;
		belowPrimary?: Snippet;
		belowSecondary?: Snippet;
		alignPanels?: boolean;
		pairedRows?: boolean;
	}
	let {
		header,
		primary,
		secondary,
		belowPrimary,
		belowSecondary,
		pairedRows = false,
		alignPanels = false
	}: Props = $props();
</script>

<!-- The container follows the sidebar. On phones the primary task comes first,
     followed by the secondary task and then supporting history. -->
<div class="workspace-canvas">
	{@render header()}
	<div
		class={cn(
			'grid min-w-0 items-start gap-4 sm:gap-5 @min-[54rem]:grid-cols-2',
			belowPrimary && !pairedRows && '@min-[54rem]:grid-rows-[auto_auto_1fr]'
		)}
	>
		<div class={cn('min-w-0', alignPanels && 'grid self-stretch')}>{@render primary()}</div>
		<div
			class={cn(
				'min-w-0 space-y-4 sm:space-y-5',
				belowPrimary && !pairedRows && '@min-[54rem]:row-span-2',
				alignPanels && 'grid self-stretch'
			)}
		>
			{@render secondary()}
		</div>
		{#if belowPrimary}
			<div class={cn('min-w-0', !pairedRows && '@min-[54rem]:row-span-2')}>
				{@render belowPrimary()}
			</div>
		{/if}
		{#if belowSecondary}<div class="min-w-0">{@render belowSecondary()}</div>{/if}
	</div>
</div>
