<script lang="ts">
	import type { Snippet } from 'svelte';
	import type { LucideIcon } from '@lucide/svelte';

	interface Props {
		icon: LucideIcon;
		message: string;
		/** A way out of the state, such as a Try again button. */
		action?: Snippet;
	}

	let { icon: Icon, message, action }: Props = $props();
</script>

<div class="flex flex-col items-center justify-center py-12 text-center">
	<div class="mb-3 rounded-full bg-muted p-3">
		<Icon class="h-6 w-6 text-muted-foreground" />
	</div>
	<p class="text-sm text-muted-foreground">{message}</p>
	{#if action}
		<div class="mt-4">
			{@render action()}
		</div>
	{/if}
</div>
