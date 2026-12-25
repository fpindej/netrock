<script lang="ts">
	import * as m from '#lib/paraglide/messages';
	import {
		navigationProgress,
		stopNavigationProgress,
		syncNavigationProgress
	} from '#lib/state/navigation-progress.svelte.ts';

	$effect(syncNavigationProgress);
	$effect(() => stopNavigationProgress);
</script>

{#if navigationProgress.visible}
	<div
		role="progressbar"
		aria-label={m.nav_loadingPage()}
		class="pointer-events-none fixed inset-x-0 top-[env(safe-area-inset-top,0px)] z-60 h-1 overflow-hidden bg-primary/20"
	>
		<div class="animate-navigation-progress h-full w-1/3 bg-primary motion-reduce:w-full"></div>
	</div>
{/if}
