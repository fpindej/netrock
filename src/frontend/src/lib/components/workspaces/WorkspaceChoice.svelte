<script lang="ts">
	import { Check } from '@lucide/svelte';
	import type { WorkspaceDestination } from '#lib/types';
	interface Props {
		destination: WorkspaceDestination;
		reference?: string;
		active: boolean;
	}
	let { destination, reference, active }: Props = $props();
</script>

<span class="min-w-0 flex-1 wrap-anywhere">
	<bdi>{destination.name}</bdi>
	{#if reference}
		<span class="block font-mono text-xs text-muted-foreground">
			{reference}
		</span>
	{/if}
</span>
{#if active}<Check aria-hidden="true" />{/if}
