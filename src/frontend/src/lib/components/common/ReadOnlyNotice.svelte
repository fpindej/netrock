<script lang="ts">
	import { Lock } from '@lucide/svelte';
	import { cn } from '#lib/utils/index.ts';

	interface Props {
		message?: string;
		/** A bold first line, for a notice that states a lock and then explains it. */
		title?: string;
		/** `muted` is a tinted strip; `dashed` a dashed card, like a locked role on the ladder. */
		variant?: 'muted' | 'dashed';
	}

	let { message, title, variant = 'muted' }: Props = $props();
</script>

<div
	class={cn(
		'flex items-start gap-2 text-sm',
		variant === 'dashed'
			? 'gap-3 rounded-xl border border-dashed bg-muted/40 p-4'
			: 'rounded-md bg-muted px-3 py-2 text-muted-foreground'
	)}
>
	<Lock
		class={cn('mt-0.5 h-4 w-4 shrink-0', variant === 'dashed' && 'text-muted-foreground')}
		aria-hidden="true"
	/>
	<div class="min-w-0 space-y-0.5 break-words">
		{#if title}
			<p class="font-semibold">{title}</p>
		{/if}
		{#if message}
			<p class={cn(variant === 'dashed' && 'text-muted-foreground')}>{message}</p>
		{/if}
	</div>
</div>
