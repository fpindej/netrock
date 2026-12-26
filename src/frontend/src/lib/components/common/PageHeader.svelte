<script lang="ts">
	import type { Snippet } from 'svelte';

	interface Props {
		title: string;
		/** Plain supporting line under the title. */
		description?: string;
		/** Rich supporting content under the title (badges, masked values); rendered after `description`. */
		meta?: Snippet;
		/** Optional actions rendered beside the title from `sm` up, below it on narrow screens. */
		actions?: Snippet;
	}

	let { title, description, meta, actions }: Props = $props();
</script>

<!-- The one page heading. The shell shows no other title bar, so this carries the hierarchy:
     a strong title, a quiet supporting line and no rule under it. Long unbroken names wrap. -->
<header class="flex flex-col gap-4 sm:flex-row sm:items-end sm:justify-between">
	<div class="min-w-0 space-y-1.5">
		<h1
			class="text-[1.75rem] leading-tight font-bold tracking-[-0.035em] [overflow-wrap:anywhere] sm:text-[2rem]"
		>
			{title}
		</h1>
		{#if description}
			<p class="max-w-prose text-sm text-muted-foreground">{description}</p>
		{/if}
		{#if meta}
			{@render meta()}
		{/if}
	</div>
	{#if actions}
		<!-- empty:hidden: a view-only page may render no actions at all; drop the gap with them. -->
		<div class="flex shrink-0 flex-col gap-2 empty:hidden sm:flex-row sm:items-center">
			{@render actions()}
		</div>
	{/if}
</header>
