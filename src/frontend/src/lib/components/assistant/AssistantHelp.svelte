<!--
	Read-only product help, laid out as the assistant panel: mark, title and optional close; a muted
	disclosure line; the answer; suggested questions; and a composer with a removable page chip.
	Sends only the question, the app language and the page label (unless the user removes it); never
	page contents, URLs or account data. The answer is untrusted model output, rendered as plain text.
	Independent of placement: a page card and the shell's floating panel host it alike. Hosts render it
	only when `getAssistantAvailability` says so.
-->
<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import { Textarea } from '#lib/components/ui/textarea';
	import { browserClient, getErrorMessage, getRetryAfterSeconds, isRateLimited } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import { ArrowUp, CircleAlert, Loader2, Sparkles, X } from '@lucide/svelte';
	import { onDestroy } from 'svelte';

	interface Props {
		/** Localized name of the current page, sent as context unless the user removes it. */
		routeLabel?: string;
		/** Suggested questions shown as pills; a click asks it. Defaults to general account questions. */
		suggestions?: string[];
		/** Shows a close button in the header when the host can close the assistant (a panel). */
		onClose?: () => void;
		/** Prefix for element ids, so two instances on one page stay unique. */
		idPrefix?: string;
	}

	let { routeLabel, suggestions, onClose, idPrefix = 'assistant-help' }: Props = $props();

	const MAX_QUESTION_LENGTH = 1000;
	/** The counter appears only near the limit, to keep the composer quiet. */
	const COUNTER_THRESHOLD = 800;

	let question = $state('');
	let sendContext = $state(true);
	let pending = $state(false);
	let answer = $state<{ text: string; model: string } | null>(null);
	let failure = $state<string | null>(null);
	let cancelled = $state(false);
	let controller: AbortController | null = null;
	const cooldown = createCooldown();

	let trimmed = $derived(question.trim());
	let contextLabel = $derived(sendContext && routeLabel ? routeLabel : null);
	let busy = $derived(pending || cooldown.active);
	let canAsk = $derived(trimmed.length > 0 && question.length <= MAX_QUESTION_LENGTH && !busy);
	let suggestedQuestions = $derived(
		suggestions ?? [
			m.assistant_help_suggestion_twoFactor(),
			m.assistant_help_suggestion_password(),
			m.assistant_help_suggestion_activity()
		]
	);

	const titleId = $derived(`${idPrefix}-title`);
	const questionId = $derived(`${idPrefix}-question`);
	const hintId = $derived(`${idPrefix}-hint`);
	const counterId = $derived(`${idPrefix}-counter`);

	async function send(text: string) {
		const request = new AbortController();
		controller = request;
		pending = true;
		answer = null;
		failure = null;
		cancelled = false;

		try {
			const { data, response, error } = await browserClient.POST('/api/v1/assistant/help', {
				body: { question: text, locale: getLocale(), routeLabel: contextLabel },
				signal: request.signal
			});

			if (response.ok && data) {
				answer = { text: data.answer, model: data.model };
			} else if (isRateLimited(response)) {
				const retryAfter = getRetryAfterSeconds(response);
				if (retryAfter) cooldown.start(retryAfter);
				failure = retryAfter
					? m.error_rateLimitedDescriptionWithRetry({ seconds: retryAfter })
					: m.error_rateLimitedDescription();
			} else {
				failure = getErrorMessage(error, m.assistant_help_error());
			}
		} catch {
			if (request.signal.aborted) cancelled = true;
			else failure = m.assistant_help_error();
		} finally {
			if (controller === request) controller = null;
			pending = false;
		}
	}

	function submit(event: SubmitEvent) {
		event.preventDefault();
		if (canAsk) void send(trimmed);
	}

	function askSuggestion(text: string) {
		if (busy) return;
		question = text;
		void send(text);
	}

	/** Enter sends, Shift+Enter adds a line; never while an IME composition is open. */
	function onKeydown(event: KeyboardEvent) {
		if (event.key !== 'Enter' || event.shiftKey || event.isComposing) return;
		event.preventDefault();
		if (event.currentTarget instanceof HTMLTextAreaElement)
			event.currentTarget.form?.requestSubmit();
	}

	function cancel() {
		controller?.abort();
	}

	onDestroy(() => controller?.abort());
</script>

<section class="flex flex-col gap-4" aria-labelledby={titleId}>
	<header class="flex min-h-11 items-center gap-2">
		<Sparkles class="size-4 shrink-0 text-primary" aria-hidden="true" />
		<h2 id={titleId} class="min-w-0 truncate text-base font-semibold">
			{m.assistant_help_title()}
		</h2>
		{#if onClose}
			<Button
				variant="ghost"
				size="icon"
				class="ms-auto size-11 shrink-0 rounded-xl"
				aria-label={m.assistant_help_close()}
				title={m.assistant_help_close()}
				onclick={onClose}
			>
				<X class="size-5" aria-hidden="true" />
			</Button>
		{/if}
	</header>

	<p id={hintId} class="-mt-2 text-sm text-muted-foreground">
		{contextLabel ? m.assistant_help_privacy() : m.assistant_help_privacyWithoutContext()}
	</p>

	<div aria-live="polite" class="min-h-16">
		{#if pending}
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
		{:else if answer}
			<div class="space-y-2">
				<p class="text-base leading-relaxed [overflow-wrap:anywhere] whitespace-pre-wrap">
					{answer.text}
				</p>
				<p class="text-xs [overflow-wrap:anywhere] text-muted-foreground">
					{m.assistant_help_attribution({ model: answer.model })}
				</p>
			</div>
		{:else}
			<p class="text-base leading-relaxed">{m.assistant_help_empty()}</p>
		{/if}
	</div>

	{#if suggestedQuestions.length > 0}
		<ul class="flex flex-wrap gap-2" aria-label={m.assistant_help_suggestionsLabel()}>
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

	<form
		class="rounded-xl border border-primary bg-background p-3 focus-within:ring-2 focus-within:ring-ring/40"
		onsubmit={submit}
	>
		<Label for={questionId} class="sr-only">{m.assistant_help_questionLabel()}</Label>
		<Textarea
			id={questionId}
			bind:value={question}
			rows={2}
			maxlength={MAX_QUESTION_LENGTH}
			placeholder={m.assistant_help_questionPlaceholder()}
			disabled={pending}
			aria-describedby={question.length >= COUNTER_THRESHOLD ? `${hintId} ${counterId}` : hintId}
			onkeydown={onKeydown}
			class="min-h-12 resize-none rounded-none border-0 bg-transparent p-1 shadow-none focus-visible:ring-0 focus-visible:ring-offset-0"
		/>
		{#if question.length >= COUNTER_THRESHOLD}
			<p id={counterId} class="px-1 text-end text-xs text-muted-foreground">
				{m.assistant_help_characterCount({ count: question.length, max: MAX_QUESTION_LENGTH })}
			</p>
		{/if}
		<div class="mt-2 flex flex-wrap items-center gap-2">
			{#if contextLabel}
				<span
					class="inline-flex max-w-full min-w-0 items-center rounded-full bg-muted ps-3 text-sm"
					title={m.assistant_help_context({ label: contextLabel })}
				>
					<span class="sr-only">{m.assistant_help_context({ label: contextLabel })}</span>
					<span class="min-w-0 truncate" aria-hidden="true">{contextLabel}</span>
					<button
						type="button"
						class="inline-flex size-11 shrink-0 items-center justify-center rounded-full text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none disabled:opacity-50"
						aria-label={m.assistant_help_removeContext()}
						title={m.assistant_help_removeContext()}
						disabled={pending}
						onclick={() => (sendContext = false)}
					>
						<X class="size-4" aria-hidden="true" />
					</button>
				</span>
			{/if}
			<span class="ms-auto text-sm text-muted-foreground">{m.assistant_help_readOnly()}</span>
			{#if pending}
				<Button type="button" variant="outline" class="min-h-11 rounded-xl" onclick={cancel}>
					{m.assistant_help_cancel()}
				</Button>
			{:else}
				<Button
					type="submit"
					size="icon"
					class="size-11 shrink-0 rounded-xl"
					disabled={!canAsk}
					aria-label={cooldown.active
						? m.common_waitSeconds({ seconds: cooldown.remaining })
						: m.assistant_help_ask()}
					title={m.assistant_help_ask()}
				>
					<ArrowUp class="size-5" aria-hidden="true" />
				</Button>
			{/if}
		</div>
	</form>
</section>
