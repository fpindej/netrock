<!--
	Read-only product help. Sends only the typed question, the app language and an optional page label
	the user can remove; never page contents, URLs or account data. The answer is untrusted model output
	and is rendered as plain text. Self-contained, so a shell panel can host it as well as a page card.
-->
<script lang="ts">
	import * as Alert from '#lib/components/ui/alert';
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import { Textarea } from '#lib/components/ui/textarea';
	import { browserClient, getErrorMessage, getRetryAfterSeconds, isRateLimited } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import { CircleAlert, Loader2, Sparkles, X } from '@lucide/svelte';
	import { onDestroy } from 'svelte';

	interface Props {
		/** Localized name of the current page, sent as context unless the user removes it. */
		routeLabel?: string;
		/** Prefix for element ids, so two instances on one page stay unique. */
		idPrefix?: string;
	}

	let { routeLabel, idPrefix = 'assistant-help' }: Props = $props();

	const MAX_QUESTION_LENGTH = 1000;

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
	let canAsk = $derived(
		trimmed.length > 0 && question.length <= MAX_QUESTION_LENGTH && !pending && !cooldown.active
	);

	const questionId = $derived(`${idPrefix}-question`);
	const hintId = $derived(`${idPrefix}-hint`);
	const counterId = $derived(`${idPrefix}-counter`);

	async function ask(event: SubmitEvent) {
		event.preventDefault();
		if (!canAsk) return;

		const request = new AbortController();
		controller = request;
		pending = true;
		answer = null;
		failure = null;
		cancelled = false;

		try {
			const { data, response, error } = await browserClient.POST('/api/v1/assistant/help', {
				body: { question: trimmed, locale: getLocale(), routeLabel: contextLabel },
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

	function cancel() {
		controller?.abort();
	}

	onDestroy(() => controller?.abort());
</script>

<div class="space-y-4">
	<form class="space-y-3" onsubmit={ask}>
		<div class="space-y-2">
			<Label for={questionId}>{m.assistant_help_questionLabel()}</Label>
			<Textarea
				id={questionId}
				bind:value={question}
				rows={3}
				maxlength={MAX_QUESTION_LENGTH}
				placeholder={m.assistant_help_questionPlaceholder()}
				disabled={pending}
				aria-describedby="{hintId} {counterId}"
				class="resize-y"
			/>
			<p id={counterId} class="text-end text-xs text-muted-foreground" aria-live="off">
				{m.assistant_help_characterCount({ count: question.length, max: MAX_QUESTION_LENGTH })}
			</p>
		</div>

		{#if contextLabel}
			<div class="flex flex-wrap items-center gap-2">
				<span
					class="inline-flex min-h-11 max-w-full items-center gap-1 rounded-full border bg-muted/40 ps-3 text-sm"
				>
					<span class="min-w-0 truncate">{m.assistant_help_context({ label: contextLabel })}</span>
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
			</div>
		{/if}

		<p id={hintId} class="text-xs text-muted-foreground">
			{contextLabel ? m.assistant_help_privacy() : m.assistant_help_privacyWithoutContext()}
		</p>

		<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
			{#if pending}
				<Button type="button" variant="outline" class="w-full sm:w-auto" onclick={cancel}>
					{m.assistant_help_cancel()}
				</Button>
			{/if}
			<Button type="submit" class="w-full sm:w-auto" disabled={!canAsk}>
				{#if cooldown.active}
					{m.common_waitSeconds({ seconds: cooldown.remaining })}
				{:else if pending}
					<Loader2 class="me-2 h-4 w-4 motion-safe:animate-spin" aria-hidden="true" />
					{m.assistant_help_asking()}
				{:else}
					<Sparkles class="me-2 h-4 w-4" aria-hidden="true" />
					{m.assistant_help_ask()}
				{/if}
			</Button>
		</div>
	</form>

	<div aria-live="polite" class="space-y-3">
		{#if failure}
			<Alert.Root variant="destructive">
				<CircleAlert class="h-4 w-4" aria-hidden="true" />
				<Alert.Title>{m.assistant_help_errorTitle()}</Alert.Title>
				<Alert.Description>{failure}</Alert.Description>
			</Alert.Root>
		{:else if cancelled}
			<p class="text-sm text-muted-foreground">{m.assistant_help_cancelled()}</p>
		{:else if answer}
			<section
				class="space-y-2 rounded-md border bg-muted/40 p-4"
				aria-labelledby="{idPrefix}-answer"
			>
				<h3 id="{idPrefix}-answer" class="text-sm font-medium">{m.assistant_help_answerTitle()}</h3>
				<p class="text-sm [overflow-wrap:anywhere] whitespace-pre-wrap">{answer.text}</p>
				<p class="text-xs [overflow-wrap:anywhere] text-muted-foreground">
					{m.assistant_help_attribution({ model: answer.model })}
				</p>
			</section>
		{/if}
	</div>
</div>
