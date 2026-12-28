<script lang="ts">
	import {
		conversationChoice,
		fundingChoices,
		platformDefault,
		sameSelection,
		type ChatBinding,
		type Selection
	} from './assistant-funding';
	import ModelCostWarning from './ModelCostWarning.svelte';
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import { Textarea } from '#lib/components/ui/textarea';
	import { getErrorCode, getErrorMessage, getRetryAfterSeconds, isRateLimited } from '#lib/api';
	import { ask, personalKeys, type ChatWorkspace } from './assistant-client';
	import { readAnswer } from './answer-stream';
	import { createCooldown } from '#lib/state';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import { ArrowUp, Maximize2, CircleAlert, Loader2, Sparkles, X } from '@lucide/svelte';

	import { History, ArrowLeft } from '@lucide/svelte';
	import AssistantConversations from './AssistantConversations.svelte';
	import type { AssistantStatus, AssistantConversation } from '#lib/types';
	import { onDestroy, tick } from 'svelte';

	interface Props {
		status: AssistantStatus;
		visible?: boolean;
		usedToday?: number;
		userLimit?: number;
		sharedLimitReached?: boolean;
		workspace: ChatWorkspace;
		workspaceLabel?: string;
		navigate?: (question: string) => Promise<string>;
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

	let {
		status,
		visible = true,
		usedToday,
		userLimit,
		sharedLimitReached,
		workspace,
		workspaceLabel,
		navigate,
		routeLabel,
		suggestions,
		onClose,
		onExpand,
		verify,
		onDenied
	}: Props = $props();

	const MAX_QUESTION_LENGTH = 1000;
	/** The counter appears only near the limit, to keep the composer quiet. */
	const COUNTER_THRESHOLD = 800;

	let question = $state('');
	let sendContext = $state(true);
	let pending = $state(false);
	let partial = $state('');
	interface Prompt extends Partial<Selection> {
		previousCredentialRevision?: string;
		conversationId?: string;
		question: string;
		locale: string;
		routeLabel: string | null;
	}
	let history = $state<{ prompt: Prompt; text: string; model: string }[]>([]);
	let last = $state<Prompt>();
	let transcript = $state<HTMLDivElement | null>(null);
	let form = $state<HTMLFormElement>();

	let failure = $state<string | null>(null);
	let cancelled = $state(false);
	let controller: AbortController | null = null;
	const cooldown = createCooldown();

	let conversations = $state(false);
	let conversationId = $state<string>();
	let bound = $state(false);
	let chosen = $state<Selection>();
	let keyList = $state<Record<string, string>>({});
	let loadingKeys = $state(false);
	let keysFailed = $state(false);
	let opened = $state<ChatBinding>();
	let uncertain = $state(false);
	let previousCredentialRevision = $state<string>();
	let choices = $derived(fundingChoices(status, keyList));
	let current = $derived(opened && conversationChoice(opened, choices));
	let replacement = $derived(
		opened?.credentialRevision &&
			current &&
			current.credentialRevision !== opened.credentialRevision
			? current
			: undefined
	);
	let selection = $derived(
		chosen ??
			(opened
				? replacement
					? undefined
					: current
				: loadingKeys || keysFailed
					? undefined
					: platformDefault(status, choices))
	);
	let modelIndex = $derived(choices.findIndex((choice) => sameSelection(choice, selection)));

	function payer(choice: Selection) {
		switch (choice.fundingSource) {
			case 'Workspace':
				return m.assistant_chat_workspace();
			case 'Personal':
				return m.assistant_chat_personal();
			case 'Platform':
				return m.assistant_chat_platform();
		}
	}

	$effect(() => {
		keysFailed = false;
		if (!visible || !Object.keys(status.personalModels ?? {}).length) {
			loadingKeys = false;
			keyList = {};
			return;
		}
		const abort = new AbortController();
		loadingKeys = true;
		void personalKeys(workspace, abort.signal)
			.then(({ data }) => {
				if (abort.signal.aborted) return;
				keysFailed = !data;
				keyList = Object.fromEntries(
					(data?.keys ?? []).filter((k) => k.usable).map((k) => [k.provider, k.revision])
				);
			})
			.catch(() => {
				if (abort.signal.aborted) return;
				keysFailed = true;
				keyList = {};
			})
			.finally(() => {
				if (!abort.signal.aborted) loadingKeys = false;
			});
		return () => abort.abort();
	});
	function selectChat(chat?: AssistantConversation) {
		chosen = undefined;
		previousCredentialRevision = undefined;
		bound = !!chat?.turnCount;
		opened = bound ? chat : undefined;
		uncertain = false;
		conversationId = chat?.id;
		history = (chat?.turns ?? []).map((turn) => ({
			prompt: { question: turn.question, locale: getLocale(), routeLabel: null },
			text: turn.answer,
			model: turn.provider ? turn.provider + ' / ' + turn.model : turn.model
		}));
		question = '';
		last = undefined;
		failure = null;
		cancelled = false;
		conversations = false;
		void tick().then(() => {
			document.getElementById(questionId)?.focus({ preventScroll: true });
			showLatest();
		});
	}
	// Scroll the active chat surface only, leaving the underlying workspace in place.
	function showLatest() {
		const turn = transcript?.querySelector('[data-latest]');
		if (!turn || !transcript) return;
		const pane =
			transcript.scrollHeight > transcript.clientHeight ? transcript : transcript.parentElement;
		if (pane) pane.scrollTop += turn.getBoundingClientRect().top - pane.getBoundingClientRect().top;
	}

	let trimmed = $derived(question.trim());
	let contextLabel = $derived(
		pending && last ? last.routeLabel : sendContext && routeLabel ? routeLabel : null
	);
	let busy = $derived(pending || cooldown.active);
	let canAsk = $derived(
		!uncertain && trimmed.length > 0 && question.length <= MAX_QUESTION_LENGTH && !busy
	);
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
		prompt: Prompt = {
			question: text,
			locale: getLocale(),
			routeLabel: contextLabel,
			...selection,
			...(previousCredentialRevision ? { previousCredentialRevision } : {}),
			...(conversationId ? { conversationId } : {})
		}
	) {
		if (busy) return;
		if (navigate) {
			try {
				pending = true;
				const action = await navigate(text);
				if (action === 'opened') {
					failure = null;
					last = undefined;
					cancelled = false;
					question = '';
					return;
				}
				if (action === 'unknown') {
					failure = m.assistant_nav_unknown();
					last = undefined;
					return;
				}
			} catch {
				failure = m.assistant_nav_unknown();
				last = undefined;
				return;
			} finally {
				pending = false;
			}
		}
		if (status.membershipId !== workspace.expectedMembershipId || !status.isAvailable) {
			onDenied?.();
			return;
		}
		if (uncertain) return;
		if (
			loadingKeys ||
			modelIndex < 0 ||
			!selection ||
			!sameSelection(selection, prompt) ||
			prompt.previousCredentialRevision !== previousCredentialRevision
		) {
			failure = loadingKeys
				? m.assistant_keys_loading()
				: bound
					? m.assistant_chat_connectionUnavailable()
					: m.assistant_chat_no_model();
			last = undefined;
			return;
		}
		// Copy only the selected destination, before any asynchronous delivery checks.
		const sent = { ...selection };
		last = prompt;
		const request = new AbortController();
		controller = request;
		pending = true;

		failure = null;
		cancelled = false;

		try {
			await tick();
			request.signal.throwIfAborted();
			showLatest();
			form?.querySelector<HTMLElement>('[data-stop]')?.focus({ preventScroll: true });
			if (verify && !(await verify())) return;
			request.signal.throwIfAborted();
			// A cancelled or lost response might already have committed a replacement. Never replay it blindly.
			uncertain = !!prompt.previousCredentialRevision;
			const { data, response, error } = await ask(workspace, prompt, request.signal);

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

				if (conversationId) {
					bound = true;
					opened = { ...sent, personal: sent.fundingSource === 'Personal' };
					chosen = undefined;
					uncertain = false;
					previousCredentialRevision = undefined;
				}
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
				const restore = form?.contains(document.activeElement);
				pending = false;
				partial = '';
				await tick();
				if (restore) document.getElementById(questionId)?.focus({ preventScroll: true });
				showLatest();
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
	class="relative flex h-full min-h-0 [scrollbar-width:none] flex-col gap-3 overflow-y-auto overscroll-contain text-sm [@media(max-height:30rem)]:gap-1"
	aria-labelledby={titleId}
>
	<header class="flex min-h-11 shrink-0 items-center gap-2">
		<Sparkles class="size-4 shrink-0 text-primary" aria-hidden="true" />
		<div class="min-w-0">
			<h2 id={titleId} class="min-w-0 truncate text-base font-semibold">
				{conversations
					? m.assistant_chat_history()
					: conversationId
						? m.assistant_chat_saved()
						: m.assistant_help_title()}
			</h2>
			{#if workspaceLabel}<p class="text-xs wrap-anywhere text-muted-foreground">
					<bdi>{workspaceLabel}</bdi>
				</p>{/if}
		</div>
		<div class="ms-auto flex">
			{#if status.historyEnabled}
				<Button
					variant="ghost"
					size="icon"
					class="size-11"
					disabled={busy || loadingKeys}
					aria-label={conversations ? m.assistant_chat_back() : m.assistant_chat_history()}
					onclick={() => (conversations = !conversations)}
				>
					{#if conversations}<ArrowLeft />{:else}<History />{/if}
				</Button>
			{/if}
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
	{#if conversations}
		<AssistantConversations {workspace} current={conversationId} {verify} select={selectChat} />
	{:else}
		{#if status.isAvailable}
			<div class="flex min-w-0 shrink-0 items-center gap-2">
				<select
					aria-label={m.admin_assistant_modelLabel()}
					class="h-11 min-w-0 flex-1 truncate rounded-xl border bg-background px-2 text-sm"
					disabled={busy || loadingKeys || bound}
					value={modelIndex}
					onchange={(event) => {
						chosen = choices[Number(event.currentTarget.value)];
						last = undefined;
						failure = null;
					}}
				>
					{#if modelIndex < 0}<option value={-1} disabled>
							{bound ? m.assistant_chat_connectionUnavailable() : m.assistant_chat_no_model()}
						</option>{/if}
					{#each choices as choice, i (JSON.stringify(choice))}
						<option value={i}>
							{payer(choice)} · {choice.provider} / {choice.model}
						</option>
					{/each}
				</select>
				<span class="shrink-0 text-xs text-muted-foreground tabular-nums">
					{m.assistant_chat_usage({
						used: usedToday ?? status.usedToday,
						limit: userLimit ?? status.userLimit
					})}
				</span>
			</div>
			{#if keysFailed}<p role="status" class="text-sm text-muted-foreground">
					{m.assistant_keys_loadError()}
				</p>{/if}
			{#if uncertain && !pending}
				<p role="alert" class="text-sm">{m.assistant_chat_reopen()}</p>
				<Button
					variant="outline"
					class="min-h-11 self-start"
					onclick={() => (conversations = true)}
				>
					{m.assistant_chat_history()}
				</Button>
			{:else if replacement && (!chosen || !sameSelection(replacement, chosen))}
				<div class="flex flex-wrap items-center gap-x-2 text-sm" role="status">
					<p class="min-w-0 flex-1 basis-44 [overflow-wrap:anywhere]">
						{m.assistant_chat_changed({
							payer: payer(replacement),
							provider: replacement.provider,
							model: replacement.model
						})}
					</p>
					<Button
						variant="outline"
						class="min-h-11 rounded-xl"
						disabled={busy || loadingKeys}
						onclick={() => {
							if (!opened?.credentialRevision) return;
							last = undefined;
							previousCredentialRevision = opened.credentialRevision;
							chosen = replacement;
							failure = null;
						}}
					>
						{m.assistant_chat_accept()}
					</Button>
				</div>
			{/if}
			{#if sharedLimitReached ?? status.sharedLimitReached}
				<p class="text-sm text-muted-foreground" role="status">{m.assistant_shared_limit()}</p>
			{/if}
			<ModelCostWarning model={choices[modelIndex]?.model} />
			{#if failure && !last}<p role="alert" class="text-destructive">{failure}</p>{/if}
		{/if}

		<div
			bind:this={transcript}
			class="transcript min-h-0 flex-1 [scrollbar-width:none] space-y-4 overflow-y-auto"
		>
			<p id={hintId} class="text-sm text-muted-foreground">
				{conversationId
					? m.assistant_chat_privacy()
					: contextLabel
						? m.assistant_help_privacy()
						: m.assistant_help_privacyWithoutContext()}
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
						{:else if cancelled && !uncertain}
							<p class="text-sm text-muted-foreground">{m.assistant_help_cancelled()}</p>
						{/if}
						{#if !pending && !uncertain && last.question === trimmed && (sendContext || !last.routeLabel)}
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
	{/if}
</section>

<style>
	/* With little room, keep one scroll surface for the whole chat. */
	@container (height < 30rem) {
		.transcript {
			flex: none;
			overflow: visible;
		}
	}
</style>
