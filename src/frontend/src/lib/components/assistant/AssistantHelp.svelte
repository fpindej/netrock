<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import { Textarea } from '#lib/components/ui/textarea';
	import {
		browserClient,
		getErrorCode,
		getErrorMessage,
		getRetryAfterSeconds,
		isRateLimited
	} from '#lib/api';
	import { readAnswer } from './answer-stream';
	import { createCooldown } from '#lib/state';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import { ArrowUp, Maximize2, CircleAlert, Loader2, Sparkles, X } from '@lucide/svelte';
	import { onDestroy, tick } from 'svelte';

	interface Props {
		/** Localized name of the current page, sent as context unless the user removes it. */
		routeLabel?: string;
		/** Suggested questions shown as pills; a click asks it. Defaults to general account questions. */
		suggestions?: string[];
		/** Shows a close button in the header when the host can close the assistant (a panel). */
		onClose?: () => void;
		onExpand?: () => void;
		verify?: () => Promise<boolean>;
		onDenied?: () => void;
	}

	let { routeLabel, suggestions, onClose, onExpand, verify, onDenied }: Props = $props();

	const MAX_QUESTION_LENGTH = 1000;
	/** The counter appears only near the limit, to keep the composer quiet. */
	const COUNTER_THRESHOLD = 800;

	let question = $state('');
	let sendContext = $state(true);
	let pending = $state(false);
	let partial = $state('');
	interface Prompt {
		question: string;
		locale: string;
		routeLabel: string | null;
	}
	let history = $state<{ prompt: Prompt; text: string; model: string }[]>([]);
	let last = $state<Prompt>();
	let transcript: HTMLDivElement | null = null;
	let form: HTMLFormElement;

	let failure = $state<string | null>(null);
	let cancelled = $state(false);
	let controller: AbortController | null = null;
	const cooldown = createCooldown();

	let trimmed = $derived(question.trim());
	let contextLabel = $derived(
		pending && last ? last.routeLabel : sendContext && routeLabel ? routeLabel : null
	);
	let busy = $derived(pending || cooldown.active);
	let canAsk = $derived(trimmed.length > 0 && question.length <= MAX_QUESTION_LENGTH && !busy);
	let suggestedQuestions = $derived(
		suggestions ?? [
			m.assistant_help_suggestion_twoFactor(),
			m.assistant_help_suggestion_password(),
			m.assistant_help_suggestion_activity()
		]
	);

	const titleId = 'assistant-help-title';
	const questionId = 'assistant-help-question';
	const hintId = 'assistant-help-hint';
	const counterId = 'assistant-help-counter';

	async function send(
		text: string,
		prompt: Prompt = { question: text, locale: getLocale(), routeLabel: contextLabel }
	) {
		if (busy) return;
		last = prompt;
		const request = new AbortController();
		controller = request;
		pending = true;

		failure = null;
		cancelled = false;

		try {
			await tick();
			request.signal.throwIfAborted();
			transcript?.querySelector('[data-latest]')?.scrollIntoView({ block: 'start' });
			form.querySelector<HTMLElement>('[data-stop]')?.focus({ preventScroll: true });
			if (verify && !(await verify())) return;
			request.signal.throwIfAborted();
			const { data, response, error } = await browserClient.POST('/api/v1/assistant/help', {
				body: prompt,
				headers: { Accept: 'application/x-ndjson' },
				parseAs: 'stream',
				signal: request.signal
			});

			request.signal.throwIfAborted();
			if (
				[401, 403, 404].includes(response.status) ||
				[
					'assistant_not_available',
					'assistant_disabled_by_environment',
					'assistant_not_configured'
				].includes(getErrorCode(error) ?? '')
			) {
				onDenied?.();
			} else if (response.ok && data) {
				const result = await readAnswer(data, request.signal, (delta) => (partial += delta));
				request.signal.throwIfAborted();
				if ('code' in result) {
					if (result.code === 'assistant_not_available') onDenied?.();
					else failure = getErrorMessage(result, m.assistant_help_error());
					return;
				}
				if (verify && !(await verify())) return;
				request.signal.throwIfAborted();
				history.push({
					prompt,
					text: partial,
					model: result.provider ? `${result.provider} / ${result.model}` : result.model
				});
				question = '';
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
			if (!request.signal.aborted) failure = m.assistant_help_error();
		} finally {
			if (controller === request) {
				controller = null;
				const restore = form.contains(document.activeElement);
				pending = false;
				partial = '';
				await tick();
				if (restore) document.getElementById(questionId)?.focus({ preventScroll: true });
				transcript?.querySelector('[data-latest]')?.scrollIntoView({ block: 'start' });
			}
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
		controller = null;
		pending = false;
		partial = '';
		cancelled = true;
		void tick().then(() => document.getElementById(questionId)?.focus({ preventScroll: true }));
	}

	onDestroy(() => {
		controller?.abort();
		controller = null;
	});
</script>

<section
	class="flex h-full min-h-0 flex-col gap-3 text-sm [@media(max-height:30rem)]:gap-1"
	aria-labelledby={titleId}
>
	<header class="flex min-h-11 shrink-0 items-center gap-2">
		<Sparkles class="size-4 shrink-0 text-primary" aria-hidden="true" />
		<h2 id={titleId} class="min-w-0 truncate text-base font-semibold">
			{m.assistant_help_title()}
		</h2>
		<div class="ms-auto flex">
			{#if onExpand}
				<Button
					variant="ghost"
					size="icon"
					class="size-11 rounded-xl"
					aria-label={m.assistant_help_expand()}
					title={m.assistant_help_expand()}
					onclick={onExpand}
				>
					<Maximize2 class="size-4" aria-hidden="true" />
				</Button>
			{/if}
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
		</div>
	</header>

	<div
		bind:this={transcript}
		class="min-h-0 flex-1 [scrollbar-width:none] space-y-4 overflow-y-auto overscroll-contain"
	>
		<p id={hintId} class="text-sm text-muted-foreground">
			{contextLabel ? m.assistant_help_privacy() : m.assistant_help_privacyWithoutContext()}
		</p>

		<div aria-live="polite" class="space-y-4 [overflow-wrap:anywhere]">
			{#each history as turn, i (turn)}
				<div
					class="space-y-2"
					data-latest={i === history.length - 1 && !failure && !cancelled && !pending
						? true
						: undefined}
				>
					<p class="ms-auto w-fit max-w-[90%] rounded-xl bg-muted px-3 py-2 whitespace-pre-wrap">
						{turn.prompt.question}
					</p>
					{#if turn.prompt.routeLabel}<p class="text-end text-xs text-muted-foreground">
							{m.assistant_help_context({ label: turn.prompt.routeLabel })}
						</p>{/if}
					<p class="leading-relaxed whitespace-pre-wrap">{turn.text}</p>
					<p class="text-xs text-muted-foreground">
						{m.assistant_help_attribution({ model: turn.model })}
					</p>
				</div>
			{/each}
			{#if last && (pending || failure || cancelled)}
				<div data-latest class="space-y-2">
					<p class="ms-auto w-fit max-w-[90%] rounded-xl bg-muted px-3 py-2 whitespace-pre-wrap">
						{last.question}
					</p>
					{#if last.routeLabel}<p class="text-end text-xs text-muted-foreground">
							{m.assistant_help_context({ label: last.routeLabel })}
						</p>{/if}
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
					{#if !pending && last.question === trimmed && (sendContext || !last.routeLabel)}
						<Button
							variant="outline"
							class="min-h-11 rounded-full"
							disabled={busy}
							onclick={() => {
								if (last) void send(last.question, last);
							}}
						>
							{m.assistant_help_retry()}
						</Button>
					{/if}
				</div>
			{:else if !history.length}
				<p class="leading-relaxed">{m.assistant_help_empty()}</p>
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
	</div>
	<form
		bind:this={form}
		class="shrink-0 rounded-xl border border-primary bg-background p-3 focus-within:ring-2 focus-within:ring-ring/40"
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
			class="h-12 min-h-11 resize-none rounded-none border-0 bg-transparent p-1 shadow-none focus-visible:ring-0 focus-visible:ring-offset-0"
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
				<Button
					data-stop
					type="button"
					variant="outline"
					class="min-h-11 rounded-xl"
					onclick={cancel}
				>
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
