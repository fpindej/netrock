<script lang="ts">
	import { LoaderCircle } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { cn } from '#lib/utils';

	interface Props {
		class?: string;
	}

	let { class: className }: Props = $props();
</script>

<div
	role="status"
	class={cn('pending-indicator flex items-center justify-center py-12', className)}
>
	<span class="sr-only">{m.nav_loadingPage()}</span>
	<LoaderCircle aria-hidden="true" class="h-6 w-6 text-muted-foreground motion-safe:animate-spin" />
</div>
