<script lang="ts">
	import { CircleAlert, Loader2 } from '@lucide/svelte';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';

	interface Prompt {
		question: string;
		routeLabel: string | null;
	}
	interface Props {
		history: { prompt: Prompt; text: string; model: string }[];
		last?: Prompt;
		pending: boolean;
		cancelled: boolean;
		failure: string | null;
		partial: string;
		busy: boolean;
		retry?: () => void;
		suggestedQuestions: string[];
		askSuggestion: (question: string) => void;
	}
	let {
		history,
		last,
		pending,
		cancelled,
		failure,
		partial,
		busy,
		retry,
		suggestedQuestions,
		askSuggestion
	}: Props = $props();
</script>

{#snippet question(prompt: Prompt)}
	<p class="ms-auto w-fit max-w-[90%] rounded-xl bg-muted px-3 py-2 whitespace-pre-wrap">
		{prompt.question}
	</p>
	{#if prompt.routeLabel}<p class="text-end text-xs text-muted-foreground">
			{m.assistant_help_context({ label: prompt.routeLabel })}
		</p>{/if}
{/snippet}

<div aria-live="polite" class="space-y-4 [overflow-wrap:anywhere]">
	{#each history as turn, i (turn)}
		<div
			class="space-y-2"
			data-latest={i === history.length - 1 && !failure && !cancelled && !pending
				? true
				: undefined}
		>
			{@render question(turn.prompt)}
			<p class="leading-relaxed whitespace-pre-wrap">{turn.text}</p>
			<p class="text-xs text-muted-foreground">
				{m.assistant_help_attribution({ model: turn.model })}
			</p>
		</div>
	{/each}
	{#if last && (pending || failure || cancelled)}
		<div data-latest class={['space-y-2', pending && 'motion-safe:animate-rise']}>
			{@render question(last)}
			{#if pending}
				{#if partial}
					<p aria-busy="true" class="leading-relaxed whitespace-pre-wrap">{partial}</p>
				{/if}
				<p class="flex items-center gap-2 text-sm text-muted-foreground">
					<Loader2 class="size-4 shrink-0 motion-safe:animate-spin" aria-hidden="true" />
					{m.assistant_help_asking()}
				</p>
			{:else if failure}
				<p class="flex items-start gap-2 text-sm text-destructive">
					<CircleAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
					<span class="min-w-0 [overflow-wrap:anywhere]">{failure}</span>
				</p>
			{:else if cancelled}
				<p class="text-sm text-muted-foreground">{m.assistant_help_cancelled()}</p>
			{/if}
			{#if retry}
				<Button variant="outline" class="min-h-11 rounded-full" disabled={busy} onclick={retry}>
					{m.assistant_help_retry()}
				</Button>
			{/if}
		</div>
	{/if}
</div>
{#if !history.length && !last && !pending}
	<div class="flex min-h-full flex-col items-center justify-center gap-4 py-4">
		<h3 class="text-center text-xl font-semibold tracking-tight">
			{m.assistant_help_empty()}
		</h3>
		{#if suggestedQuestions.length > 0}
			<ul
				class="flex flex-wrap justify-center gap-2"
				aria-label={m.assistant_help_suggestionsLabel()}
			>
				{#each suggestedQuestions as suggestion (suggestion)}
					<li class="max-w-full">
						<button
							type="button"
							class="inline-flex min-h-11 max-w-full items-center rounded-full bg-muted px-4 py-2 text-start text-sm transition-colors hover:bg-muted/70 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none disabled:pointer-events-none disabled:opacity-50"
							disabled={busy}
							onclick={() => askSuggestion(suggestion)}
						>
							<span class="min-w-0 [overflow-wrap:anywhere]">{suggestion}</span>
						</button>
					</li>
				{/each}
			</ul>
		{/if}
	</div>
{/if}
