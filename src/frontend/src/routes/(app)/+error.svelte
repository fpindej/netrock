<script lang="ts">
	import { tick } from 'svelte';
	import { page } from '$app/state';
	import { refreshAll } from '$app/navigation';
	import { RotateCw } from '@lucide/svelte';
	import { ErrorState } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';
	import { focusPage } from '#lib/utils/navigation-focus.ts';

	// Automatic 503 recovery stays in the root boundary: one endpoint can return 503 while the
	// health check passes, and reloading on that would loop.
	let canRetry = $derived(page.status === 429 || page.status >= 500);
	let retrying = $state(false);

	async function retry() {
		if (retrying) return;
		retrying = true;
		try {
			await refreshAll();
			await tick();
			// The focused button is gone once the page recovers.
			if (document.activeElement === document.body) focusPage();
		} finally {
			retrying = false;
		}
	}
</script>

{#snippet retryAction()}
	<Button class="min-h-11 w-full sm:w-auto" aria-disabled={retrying} onclick={retry}>
		<RotateCw class={retrying ? 'motion-safe:animate-spin' : ''} aria-hidden="true" />
		{m.error_tryAgain()}
	</Button>
{/snippet}

<ErrorState status={page.status} action={canRetry ? retryAction : undefined} />
