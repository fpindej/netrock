<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import { LoaderCircle } from '@lucide/svelte';
	import type { WidgetStatus } from '#lib/state';
	import { cn } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		label: string;
		/** The figure, already formatted for the app language. */
		value: string;
		/** A short unit after the figure, such as "/ 4". */
		unit?: string;
		/** One line of context under the figure. */
		hint: string;
		/** Pre-resolved link to the page behind the figure. */
		href?: string;
		/** `attention` highlights a figure that asks for action. */
		tone?: 'default' | 'attention';
		/** Status of fetched data. Tiles computed from the signed-in user leave it unset. */
		status?: WidgetStatus;
		/** Retries the tile's data on its own. */
		onRetry?: () => void;
	}

	let {
		label,
		value,
		unit,
		hint,
		href,
		tone = 'default',
		status = 'ready',
		onRetry
	}: Props = $props();

	let settled = $derived(status === 'ready' || status === 'empty');
	let tileClass = $derived(
		cn(
			'flex h-full min-h-24 min-w-0 flex-col justify-between gap-2 rounded-xl border bg-card p-4 text-card-foreground sm:p-5',
			tone === 'attention' && settled && 'border-primary',
			href &&
				settled &&
				'transition-colors hover:border-primary/60 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none'
		)
	);
</script>

{#snippet body()}
	<p class="line-clamp-2 text-xs text-muted-foreground">{label}</p>
	{#if status === 'idle' || status === 'loading'}
		<div class="flex h-8 items-center">
			<LoaderCircle
				aria-hidden="true"
				class="size-4 text-muted-foreground motion-safe:animate-spin"
			/>
			<span class="sr-only">{m.dashboard_widget_loading()}</span>
		</div>
		<p class="text-xs text-muted-foreground">&nbsp;</p>
	{:else if status === 'failed'}
		<p class="text-2xl leading-8 font-semibold text-muted-foreground" aria-hidden="true">-</p>
		<div class="flex flex-wrap items-center gap-x-2" role="alert">
			<span class="text-xs text-muted-foreground">{m.dashboard_stat_failed()}</span>
			{#if onRetry}
				<Button
					variant="link"
					class="h-auto min-h-11 px-0 text-xs"
					onclick={onRetry}
					aria-label={m.dashboard_stat_retryLabel({ label })}
				>
					{m.dashboard_widget_retry()}
				</Button>
			{/if}
		</div>
	{:else if status === 'unavailable'}
		<p class="text-2xl leading-8 font-semibold text-muted-foreground" aria-hidden="true">-</p>
		<p class="text-xs text-muted-foreground">{m.dashboard_stat_unavailable()}</p>
	{:else}
		<p class="flex min-w-0 items-baseline gap-1">
			<span class="truncate text-2xl leading-8 font-semibold tracking-tight tabular-nums">
				{value}
			</span>
			{#if unit}
				<span class="shrink-0 text-sm text-muted-foreground">{unit}</span>
			{/if}
		</p>
		<p class="line-clamp-2 text-xs text-muted-foreground">{hint}</p>
	{/if}
{/snippet}

{#if href && settled}
	<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
	<a {href} class={tileClass}>
		{@render body()}
	</a>
	<!-- eslint-enable svelte/no-navigation-without-resolve -->
{:else}
	<div class={tileClass}>
		{@render body()}
	</div>
{/if}
