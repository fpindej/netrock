<script lang="ts">
	import { MapPin } from '@lucide/svelte';

	interface Props {
		/** Shows the caller pin instead of the plain dot (platform ladder only). */
		pinned?: boolean;
	}

	let { pinned = false }: Props = $props();
</script>

<!-- The node of one ladder level on the rail (see `RoleLadderRow`). -->
{#if pinned}
	<span
		class="flex size-6 items-center justify-center rounded-full bg-primary text-primary-foreground ring-4 ring-background"
	>
		<MapPin class="size-3.5" />
	</span>
{:else}
	<span class="flex size-6 items-center justify-center">
		<span class="size-2.5 rounded-full bg-muted-foreground/60 ring-4 ring-background"></span>
	</span>
{/if}
