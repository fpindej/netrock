<script lang="ts">
	import { page } from '$app/state';
	import { refreshAll } from '$app/navigation';
	import { LoaderCircle } from '@lucide/svelte';
	import { ErrorState } from '#lib/components/common';
	import * as m from '#lib/paraglide/messages';
	import { healthState } from '#lib/state';
	import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';

	let is503 = $derived(page.status === 503);

	// Auto-recover: when health polling detects the backend is back, reload.
	// refreshAll re-runs server loads - if they succeed, SvelteKit exits the
	// error boundary automatically. The hard reload is only a fallback for when
	// the boundary doesn't clear (e.g. stale client state).
	let recovering = $state(false);
	$effect(() => {
		if (is503 && healthState.online && !recovering) {
			recovering = true;
			refreshAll().then(() => {
				if (page.status === 503) window.location.reload();
			});
		}
	});
</script>

{#snippet reconnecting()}
	<div class="flex items-center gap-2 text-sm text-muted-foreground">
		<LoaderCircle class="h-4 w-4 motion-safe:animate-spin" aria-hidden="true" />
		{m.error_503_retrying()}
	</div>
{/snippet}

<main
	id={MAIN_CONTENT_ID}
	tabindex="-1"
	class="flex min-h-dvh flex-col justify-center bg-background px-4 py-12 sm:px-6 lg:px-8"
>
	<ErrorState status={page.status} action={is503 ? reconnecting : undefined} />
</main>
