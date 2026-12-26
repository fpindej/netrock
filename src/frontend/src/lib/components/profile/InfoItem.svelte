<script lang="ts">
	import type { Snippet } from 'svelte';
	import type { LucideIcon } from '@lucide/svelte';

	interface Props {
		icon: LucideIcon;
		label: string;
		children: Snippet;
	}

	let { icon: IconComponent, label, children }: Props = $props();
</script>

<div class="flex items-start gap-3 py-4 first:pt-0 last:pb-0">
	<IconComponent class="size-4 shrink-0 text-muted-foreground" />
	<div class="flex min-w-0 flex-1 flex-wrap items-baseline justify-between gap-x-4 gap-y-2">
		<span class="text-sm leading-none font-medium">{label}</span>
		<div class="min-w-0 text-sm wrap-anywhere text-muted-foreground">
			{@render children()}
		</div>
	</div>
</div>
