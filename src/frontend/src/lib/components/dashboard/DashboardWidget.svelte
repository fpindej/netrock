<script lang="ts">
	import type { Snippet } from 'svelte';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { LoaderCircle } from '@lucide/svelte';
	import type { WidgetStatus } from '#lib/state';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		/** Widget heading; also names the region for assistive technology. */
		title: string;
		/** Pre-resolved link to the page with everything the widget summarizes. */
		href?: string;
		/** Text of the link; defaults to "View all". */
		linkLabel?: string;
		/** Status of the widget's data. Widgets without fetched data leave it unset. */
		status?: WidgetStatus;
		/** Shown when the status is `empty`. */
		emptyMessage?: string;
		/** Retries the widget's data on its own. */
		onRetry?: () => void;
		children: Snippet;
	}

	let {
		title,
		href,
		linkLabel = m.dashboard_widget_viewAll(),
		status = 'ready',
		emptyMessage,
		onRetry,
		children
	}: Props = $props();

	const headingId = $props.id();
</script>

<Card.Root class="flex h-full min-w-0 flex-col shadow-none">
	<section class="flex h-full min-w-0 flex-col" aria-labelledby={headingId}>
		<div class="flex min-h-11 items-center justify-between gap-2 ps-5 pe-2 pt-2">
			<h2 id={headingId} class="min-w-0 truncate text-sm font-medium">{title}</h2>
			{#if href}
				<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
				<a
					{href}
					class="inline-flex min-h-11 shrink-0 items-center rounded-md px-3 text-sm text-primary hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
				>
					{linkLabel}
				</a>
				<!-- eslint-enable svelte/no-navigation-without-resolve -->
			{/if}
		</div>
		<div class="flex min-w-0 flex-1 flex-col px-5 pt-1 pb-5" aria-busy={status === 'loading'}>
			{#if status === 'idle' || status === 'loading'}
				<div class="flex flex-1 items-center justify-center py-6">
					<LoaderCircle
						aria-hidden="true"
						class="size-5 text-muted-foreground motion-safe:animate-spin"
					/>
					<span class="sr-only">{m.dashboard_widget_loading()}</span>
				</div>
			{:else if status === 'failed'}
				<div class="flex flex-1 flex-col items-start justify-center gap-3 py-4" role="alert">
					<p class="text-sm text-muted-foreground">{m.dashboard_widget_failed()}</p>
					{#if onRetry}
						<Button variant="outline" class="min-h-11 w-full sm:w-auto" onclick={onRetry}>
							{m.dashboard_widget_retry()}
						</Button>
					{/if}
				</div>
			{:else if status === 'unavailable'}
				<p class="flex flex-1 items-center py-4 text-sm text-muted-foreground">
					{m.dashboard_widget_unavailable()}
				</p>
			{:else if status === 'empty'}
				<p class="flex flex-1 items-center py-4 text-sm text-muted-foreground">
					{emptyMessage}
				</p>
			{:else}
				{@render children()}
			{/if}
		</div>
	</section>
</Card.Root>
