<script lang="ts">
	import AssistantTranscript from './AssistantTranscript.svelte';
	import AssistantModelPicker from './AssistantModelPicker.svelte';
	import {
		conversationChoice,
		fundingChoices,
		sameSelection,
		type ChatBinding,
		type Selection
	} from './assistant-funding';
	import {
		defaultModel,
		costlyModel,
		modelName,
		sourceName,
		type ModelOption
	} from './assistant-models';
	import { SvelteMap } from 'svelte/reactivity';
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import { Textarea } from '#lib/components/ui/textarea';
	import { getErrorCode, getErrorMessage, getRetryAfterSeconds, isRateLimited } from '#lib/api';
	import {
		ask,
		conversations as historyClient,
		personalKeys,
		type ChatWorkspace
	} from './assistant-client';
	import { readAnswer } from './answer-stream';
	import { createCooldown } from '#lib/state';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import { ArrowUp, Maximize2, Minus, Sparkles, X } from '@lucide/svelte';

	import { History, ArrowLeft, Info, ChevronDown } from '@lucide/svelte';
	import AssistantConversations from './AssistantConversations.svelte';
	import type { AssistantStatus, AssistantConversation } from '#lib/types';
	import { onDestroy, tick } from 'svelte';

	interface Props {
		status: AssistantStatus;
		expanded?: boolean;
		visible?: boolean;
		workspace: ChatWorkspace;
		workspaceLabel?: string;
		navigate?: (question: string) => Promise<string>;
		/** Localized name of the current page, sent as context unless the user removes it. */
		routeLabel?: string;
		/** Suggested questions shown as pills; a click asks it. Defaults to general account questions. */
		suggestions?: string[];
		/** Shows a close button in the header when the host can close the assistant (a panel). */
		onClose?: () => void;
		onMinimize?: () => void;
		onExpand?: () => void;
		verify?: () => Promise<boolean>;
		onDenied?: () => void;
	}

	let {
		status,
		visible = true,
		expanded = false,
		workspace,
		workspaceLabel,
		navigate,
		routeLabel,
		suggestions,
		onClose,
		onMinimize,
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
	let controller = $state<AbortController | null>(null);
	const cooldown = createCooldown();

	let width = $state(0);
	let panel = $state<HTMLElement>();
	let conversations = $state(false);
	let collapsed = $state(false);
	let historyBusy = $state(false);
	let historyVersion = $state(0);
	let retention = $state<number>();
	let details = $state(false);
	let historyToggle = $state<HTMLButtonElement | null>(null);
	let privacyToggle = $state<HTMLButtonElement | null>(null);
	const wide = $derived(expanded && width >= 760);
	const showHistory = $derived(
		visible && (wide && status.historyEnabled ? !collapsed : conversations)
	);
	const drafts = new SvelteMap<string, { question: string; chosen?: Selection }>();
	let temporary = $state<typeof history>([]);
	let preferred = $state<Selection>();
	let confirmCharge = $state<Prompt>();
	let acknowledged = $state<Selection>();
	let confirmButton = $state<HTMLButtonElement | null>(null);
	function active() {
		return visible && panel?.isConnected;
	}
	function focusInput() {
		void tick().then(() => {
			if (visible) document.getElementById(questionId)?.focus({ preventScroll: true });
		});
	}
	function toggleHistory() {
		if (wide && status.historyEnabled) {
			collapsed = !collapsed;
			conversations = false;
		} else conversations = !conversations;
		details = false;
		if (!wide) void tick().then(() => historyToggle?.focus({ preventScroll: true }));
	}
	function escape(event: KeyboardEvent) {
		if (
			event.key !== 'Escape' ||
			event.defaultPrevented ||
			event.isComposing ||
			!visible ||
			!panel?.contains(document.activeElement)
		)
			return;
		if (confirmCharge) {
			confirmCharge = undefined;
			focusInput();
		} else if (details) {
			details = false;
			privacyToggle?.focus();
		} else if (conversations) {
			conversations = false;
			void tick().then(() => historyToggle?.focus());
		} else return;
		event.preventDefault();
	}
	$effect(() => {
		if (!visible) {
			confirmCharge = undefined;
			details = false;
		}
	});

	let chatBinding = $state<ChatBinding & Pick<AssistantConversation, 'id' | 'turnCount'>>();
	let writingSaved = false;
	const conversationId = $derived(chatBinding?.id);
	let previousCredentialRevision = $state<string>();
	let reloadRequired = $state(false);
	let reloading = $state(false);
	const bound = $derived(!!chatBinding?.turnCount);
	let chosen = $state<Selection>();
	let keyList = $state<Record<string, string>>({});
	let loadingKeys = $state(false);
	let keysReady = $state(false);
	let keyFailure = $state(false);
	let deniedKeys = $state(false);
	let retryKeys = $state(0);
	const hasPersonal = $derived(!!Object.keys(status.personalModels ?? {}).length);
	const expensive = (choice: ModelOption) => costlyModel(status, choice);
	const choices = $derived(fundingChoices(status, keyList));
	const current = $derived(
		chatBinding && bound ? conversationChoice(chatBinding, choices) : undefined
	);
	const replacement = $derived(
		chatBinding?.credentialRevision &&
			current &&
			current.credentialRevision !== chatBinding.credentialRevision
			? current
			: undefined
	);
	// Pin the first eligible default too. A refresh must never pick a new payer
	// underneath a draft, even if the previous source has disappeared.
	$effect(() => {
		if (!visible || bound || chosen || keyFailure || loadingKeys || (hasPersonal && !keysReady))
			return;
		const initial = defaultModel(choices, status, expensive);
		if (initial) chosen = initial;
	});
	const changedKey = $derived(
		replacement && !sameSelection(replacement, chosen) ? replacement : undefined
	);
	function acceptKey() {
		if (!changedKey || !chatBinding?.credentialRevision || busy || loadingKeys) return;
		previousCredentialRevision = chatBinding.credentialRevision;
		chosen = changedKey;
		acknowledged = undefined;
		failure = null;
		last = undefined;
		focusInput();
	}
	const selection = $derived(chosen ?? (replacement ? undefined : current));
	const modelIndex = $derived(choices.findIndex((choice) => sameSelection(choice, selection)));
	const unavailable = $derived((!!chosen || bound) && modelIndex < 0 && !loadingKeys);

	// Never leave consent for a superseded key on screen.
	$effect(() => {
		if (confirmCharge && !loadingKeys && modelIndex < 0) confirmCharge = undefined;
	});

	const notice = $derived(
		loadingKeys || changedKey
			? undefined
			: keyFailure
				? m.assistant_keys_loadError()
				: unavailable
					? m.assistant_model_lost()
					: choices.length
						? undefined
						: deniedKeys
							? m.assistant_model_denied()
							: hasPersonal
								? m.assistant_model_missing()
								: m.assistant_model_empty()
	);
	const placeholder = $derived(
		loadingKeys
			? m.assistant_model_loading()
			: unavailable && bound
				? m.assistant_chat_connectionUnavailable()
				: unavailable || !choices.length
					? m.assistant_model_unavailable()
					: m.assistant_model_choose()
	);
	function choose(index: number) {
		if (busy || reloadRequired || bound || loadingKeys || !choices[index]) return;
		chosen = choices[index];
		preferred = chosen;
		confirmCharge = undefined;
		last = undefined;
		failure = null;
	}
	$effect(() => {
		void retryKeys;
		keysReady = false;
		if (!visible || !hasPersonal) {
			loadingKeys = false;
			keyList = {};
			return;
		}
		const abort = new AbortController();
		loadingKeys = true;
		keyFailure = false;
		deniedKeys = false;
		keyList = {};
		void loadPersonalKeys(abort.signal).finally(() => {
			if (!abort.signal.aborted) {
				loadingKeys = false;
				keysReady = true;
			}
		});
		return () => abort.abort();
	});
	async function loadPersonalKeys(signal: AbortSignal) {
		try {
			const { data, response } = await personalKeys(workspace, signal);
			signal.throwIfAborted();
			if ([401, 403, 404].includes(response.status)) {
				onDenied?.();
				return false;
			}
			if (!data || !response.ok) throw new Error();
			deniedKeys = !data.allowed;
			keyFailure = false;
			keyList = data.allowed
				? Object.fromEntries(data.keys.filter((k) => k.usable).map((k) => [k.provider, k.revision]))
				: {};
			return true;
		} catch {
			if (!signal.aborted) {
				keyFailure = true;
				keyList = {};
			}
			return false;
		}
	}

	// A lost completion frame may hide a committed paid turn. Re-read only on
	// explicit request. Never retry a write to discover whether it succeeded.
	async function reloadChat() {
		if (!chatBinding || busy || !visible) return;
		const original = chatBinding;
		const request = new AbortController();
		controller = request;
		reloading = true;
		try {
			if (verify && !(await verify())) return;
			request.signal.throwIfAborted();
			const { data, response } = await historyClient(workspace, request.signal).get(original.id);
			request.signal.throwIfAborted();
			if ([401, 403].includes(response.status)) {
				onDenied?.();
				return;
			}
			if (verify && !(await verify())) return;
			request.signal.throwIfAborted();
			if (!active()) return;
			// A deleted or expired chat can be missing while the grant is still valid.
			if (response.status === 404) {
				drafts.delete(original.id);
				selectChat(undefined, true);
				failure = m.assistant_chat_missing();
				return;
			}
			if (!response.ok || !data || data.id !== original.id) {
				failure = m.assistant_chat_failed();
				return;
			}
			if (data.turnCount > original.turnCount && data.turns.at(-1)?.question === question.trim())
				question = '';
			retryKeys++;
			selectChat(data);
		} catch {
			if (!request.signal.aborted) failure = m.assistant_chat_failed();
		} finally {
			if (controller === request) {
				controller = null;
				reloading = false;
			}
		}
	}
	function selectChat(chat?: AssistantConversation, deleted = false) {
		if (!visible || pending) return;
		// Keep unsent drafts and temporary turns only in this membership's memory.
		// A saved chat always starts from its own server response.
		if (!conversationId) temporary = history;
		if (!deleted) drafts.set(conversationId ?? '', { question, chosen });
		const draft = drafts.get(chat?.id ?? '');
		confirmCharge = undefined;
		acknowledged = undefined;
		details = false;

		reloadRequired = false;
		chatBinding = chat;
		previousCredentialRevision = undefined;
		chosen = chat?.turnCount ? undefined : draft ? draft.chosen : preferred;
		history = chat
			? chat.turns.map((turn) => ({
					prompt: { question: turn.question, locale: getLocale(), routeLabel: null },
					text: turn.answer,
					model: modelName(turn.model)
				}))
			: temporary;
		question = draft?.question ?? '';
		historyVersion++;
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
			transcript.scrollHeight > transcript.clientHeight
				? transcript
				: transcript.closest('[data-chat-body]');
		if (pane) pane.scrollTop += turn.getBoundingClientRect().top - pane.getBoundingClientRect().top;
	}

	let trimmed = $derived(question.trim());
	let contextLabel = $derived(
		pending && last ? last.routeLabel : sendContext && routeLabel ? routeLabel : null
	);
	const busy = $derived(pending || reloading || cooldown.active || historyBusy);
	function atLimit() {
		return status.usedToday >= status.userLimit || status.sharedLimitReached;
	}
	let canAsk = $derived(trimmed.length > 0 && question.length <= MAX_QUESTION_LENGTH && !busy);
	let suggestedQuestions = $derived(
		suggestions ?? [
			...(navigate ? [m.assistant_help_settings()] : []),
			m.assistant_help_suggestion_password()
		]
	);

	const titleId = 'assistant-help-title';
	const questionId = 'assistant-help-question';
	const hintId = 'assistant-help-hint';
	const counterId = 'assistant-help-counter';

	async function unavailableChat(prompt: Prompt, signal: AbortSignal) {
		if (!prompt.conversationId || !verify) {
			onDenied?.();
			return;
		}
		// A missing saved chat can return the same error as lost access, even
		// after delivery. Verify the grant and require an explicit history read.
		if ((await verify()) && !signal.aborted) {
			reloadRequired = true;
			last = undefined;
		}
	}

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
		if (busy || !visible || confirmCharge) return;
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
		if (!active() || reloadRequired) return;
		if (status.membershipId !== workspace.expectedMembershipId || !status.isAvailable) {
			onDenied?.();
			return;
		}
		// Personal-key discovery is independent of an already pinned shared
		// connection. Keep a draft untouched while its own choice is loading.
		if (loadingKeys && modelIndex < 0) return;
		if (
			atLimit() ||
			modelIndex < 0 ||
			!selection ||
			!sameSelection(selection, prompt) ||
			prompt.previousCredentialRevision !== previousCredentialRevision
		) {
			failure = atLimit()
				? m.assistant_chat_limited()
				: bound
					? m.assistant_chat_connectionUnavailable()
					: m.assistant_chat_no_model();
			last = undefined;
			return;
		}
		if (selection.fundingSource !== 'Platform' && !sameSelection(selection, acknowledged)) {
			confirmCharge = prompt;
			await tick();
			confirmButton?.focus();
			return;
		}
		const sent = { ...selection };
		chosen = sent;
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
			if (atLimit()) {
				failure = m.assistant_chat_limited();
				return;
			}
			// Personal revisions are not part of member status. Refresh them before
			// a paid send and require fresh consent if this exact key changed.
			if (prompt.fundingSource === 'Personal' && !(await loadPersonalKeys(request.signal))) {
				if (!request.signal.aborted) last = undefined;
				return;
			}
			// Verification can publish a new shared revision while consent is pending.
			await tick();
			request.signal.throwIfAborted();
			if (!active() || !choices.some((choice) => sameSelection(choice, prompt))) {
				last = undefined;
				return;
			}
			writingSaved = !!prompt.conversationId;
			// Temporary chats have no history to reconcile an interrupted charge.
			// Restore consent only after a complete answer.
			if (!writingSaved) acknowledged = undefined;
			reloadRequired = !!prompt.previousCredentialRevision;
			const { data, response, error } = await ask(workspace, prompt, request.signal);

			request.signal.throwIfAborted();
			const code = getErrorCode(error);
			if (
				[401, 403].includes(response.status) ||
				code === 'assistant_disabled_by_environment' ||
				code === 'assistant_not_configured'
			) {
				onDenied?.();
			} else if (response.status === 404 || code === 'assistant_not_available') {
				await unavailableChat(prompt, request.signal);
			} else if (response.ok && data) {
				const result = await readAnswer(data, request.signal, (delta) => (partial += delta));
				request.signal.throwIfAborted();
				if ('code' in result) {
					reloadRequired = result.code === 'assistant_history_conflict';
					if (result.code === 'assistant_not_available')
						await unavailableChat(prompt, request.signal);
					else failure = getErrorMessage(result, m.assistant_help_error());
					return;
				}
				if (verify && !(await verify())) return;
				request.signal.throwIfAborted();

				if (chatBinding) {
					chatBinding = {
						id: chatBinding.id,
						...sent,
						personal: sent.fundingSource === 'Personal',
						turnCount: chatBinding.turnCount + 1
					};
					reloadRequired = false;
					previousCredentialRevision = undefined;
					chosen = undefined;
					historyVersion++;
				}
				if (!prompt.conversationId) acknowledged = sent;
				history.push({
					prompt,
					text: partial,
					model: modelName(result.model)
				});
				question = '';
			} else if (isRateLimited(response)) {
				reloadRequired = false;
				const retryAfter = getRetryAfterSeconds(response);
				if (retryAfter) cooldown.start(retryAfter);
				failure = retryAfter
					? m.error_rateLimitedDescriptionWithRetry({ seconds: retryAfter })
					: m.error_rateLimitedDescription();
			} else {
				reloadRequired =
					!!chatBinding && (code === 'assistant_history_conflict' || response.status >= 500);
				failure = getErrorMessage(error, m.assistant_help_error());
			}
		} catch {
			if (!request.signal.aborted) {
				reloadRequired = !!chatBinding;
				failure = m.assistant_help_error();
			}
		} finally {
			if (controller === request) {
				writingSaved = false;
				controller = null;
				const restore = form?.contains(document.activeElement);
				pending = false;
				partial = '';
				await tick();
				if (restore && active())
					document.getElementById(questionId)?.focus({ preventScroll: true });
				showLatest();
			}
		}
	}

	function submit(event: SubmitEvent) {
		event.preventDefault();
		if (canAsk && !reloadRequired) void send(trimmed);
	}

	function retry() {
		if (last) void send(last.question, routeLabel ? last : { ...last, routeLabel: null });
	}

	function askSuggestion(text: string) {
		if (busy || trimmed || reloadRequired) return;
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
		if (!controller) return;
		controller.abort();
		reloadRequired ||= writingSaved;
		writingSaved = false;
		controller = null;
		reloading = false;
		pending = false;
		partial = '';
		cancelled = !reloadRequired;
		void tick().then(() => document.getElementById(questionId)?.focus({ preventScroll: true }));
	}

	onDestroy(() => {
		controller?.abort();
		controller = null;
	});
</script>

<svelte:document onkeydown={escape} />
<section
	bind:this={panel}
	bind:clientWidth={width}
	class="flex h-full min-h-0 flex-col gap-3 text-sm [@media(max-height:30rem)]:gap-1"
	aria-labelledby={titleId}
>
	<header class="flex min-h-11 shrink-0 items-center gap-1">
		<Sparkles class="me-1 size-4 shrink-0 text-primary" aria-hidden="true" />
		<div class="min-w-0">
			<h2 id={titleId} class="truncate text-base font-semibold">
				{m.assistant_help_title()}
			</h2>
			{#if workspaceLabel}<p class="truncate text-xs text-muted-foreground" title={workspaceLabel}>
					<bdi>{workspaceLabel}</bdi>
				</p>{/if}
		</div>
		<div class="ms-auto flex items-center">
			<Button
				bind:ref={historyToggle}
				variant="ghost"
				class="min-h-11 gap-1 rounded-xl px-2 has-[>svg]:px-2"
				disabled={pending || !!confirmCharge}
				aria-expanded={!!showHistory}
				aria-label={conversations ? m.assistant_chat_back() : m.assistant_chat_history()}
				onclick={toggleHistory}
			>
				{#if conversations}<ArrowLeft />{:else}<History />{/if}
				{conversations ? m.assistant_chat_back() : m.assistant_chat_history()}
			</Button>
			{#if onMinimize}
				<Button
					variant="ghost"
					size="icon"
					class="size-11 rounded-xl"
					aria-label={m.assistant_minimize()}
					title={m.assistant_minimize()}
					onclick={onMinimize}
				>
					<Minus class="size-4" aria-hidden="true" />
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
	<div class="flex min-h-0 flex-1 gap-5">
		{#if showHistory}
			<aside
				aria-label={m.assistant_chat_history()}
				class={wide
					? 'flex min-h-0 w-72 shrink-0 flex-col border-e pe-4'
					: 'flex min-h-0 min-w-0 flex-1 flex-col'}
			>
				{#if status.historyEnabled}
					{#key historyVersion}
						<AssistantConversations
							{workspace}
							current={conversationId}
							{verify}
							{onDenied}
							select={selectChat}
							disabled={pending || reloading || loadingKeys || !!confirmCharge}
							bind:busy={historyBusy}
							bind:retention
							resume={!!temporary.length || !!drafts.get('')?.question}
							onDelete={(id) => drafts.delete(id)}
						/>
					{/key}
				{:else}
					<p class="text-muted-foreground">{m.assistant_chat_unavailable()}</p>
				{/if}
			</aside>
		{/if}
		{#if wide || !showHistory}
			<div
				data-chat-body
				class="mx-auto flex min-h-0 min-w-0 flex-1 [scrollbar-width:none] flex-col gap-2 overflow-y-auto overscroll-contain px-1 pb-1 [overflow-anchor:none]"
			>
				<div
					bind:this={transcript}
					class="transcript relative min-h-0 flex-1 [scrollbar-width:none] overflow-y-auto [overflow-anchor:none]"
				>
					<p id={hintId} class="sr-only">
						{m.assistant_help_external()} · {conversationId
							? m.assistant_chat_saved()
							: m.assistant_chat_unsaved()}
					</p>
					<AssistantTranscript
						{history}
						{last}
						{pending}
						{cancelled}
						{failure}
						{partial}
						busy={busy || !!confirmCharge}
						retry={!reloadRequired &&
						!pending &&
						last?.question === trimmed &&
						(sendContext || !last.routeLabel)
							? retry
							: undefined}
						suggestedQuestions={trimmed ? [] : suggestedQuestions}
						{askSuggestion}
					/>
				</div>
				<div
					class="flex min-h-11 shrink-0 items-center justify-between gap-2 text-xs text-muted-foreground"
				>
					{#if status.historyEnabled && !showHistory && !conversationId}
						<button
							type="button"
							class="flex min-h-11 shrink-0 items-center gap-1 rounded-lg hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring"
							disabled={pending || !!confirmCharge}
							title={m.assistant_chat_new()}
							onclick={toggleHistory}
						>
							{m.assistant_chat_unsaved()}<ChevronDown class="size-3.5" aria-hidden="true" />
						</button>
					{:else}
						<span class="shrink-0">
							{conversationId ? m.assistant_chat_saved() : m.assistant_chat_unsaved()}
						</span>
					{/if}
					<button
						type="button"
						class="flex min-h-11 items-center gap-1.5 rounded-lg px-1 text-end hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring"
						bind:this={privacyToggle}
						aria-expanded={details}
						title={m.assistant_help_details()}
						onclick={() => (details = !details)}
					>
						{m.assistant_help_external()}<Info class="size-4 shrink-0" aria-hidden="true" />
					</button>
				</div>
				{#if details}
					<div class="shrink-0 space-y-2 pb-2 text-xs leading-relaxed text-muted-foreground">
						<p>
							{contextLabel ? m.assistant_help_privacy() : m.assistant_help_privacyWithoutContext()}
						</p>
						{#if conversationId}<p>
								{m.assistant_chat_privacy()}
								{retention ? m.assistant_chat_expires({ days: retention }) : ''}
							</p>{/if}
						<p class="font-medium tabular-nums">
							{m.assistant_chat_usage({
								used: status.usedToday,
								limit: status.userLimit
							})}
						</p>
					</div>
				{/if}
				{#if status.sharedLimitReached}<p role="status">
						{m.assistant_shared_limit()}
					</p>{/if}
				{#if reloadRequired && !pending}
					<div role="status" class="flex shrink-0 flex-wrap items-center gap-2 text-sm">
						<p class="min-w-0 flex-1 basis-44">{m.assistant_chat_reopen()}</p>
						<Button variant="outline" class="min-h-11" disabled={busy} onclick={reloadChat}>
							{m.assistant_chat_reload()}
						</Button>
					</div>
				{:else if changedKey && !loadingKeys}
					<div class="flex shrink-0 flex-wrap items-center gap-x-2 gap-y-1 text-sm" role="status">
						<p class="min-w-0 flex-1 basis-44 wrap-anywhere">
							{m.assistant_chat_changed({
								payer: sourceName(changedKey.fundingSource),
								provider: changedKey.provider,
								model: modelName(changedKey.model)
							})}
						</p>
						<Button
							variant="outline"
							class="min-h-11 rounded-xl"
							disabled={busy}
							onclick={acceptKey}
						>
							{m.assistant_chat_accept()}
						</Button>
					</div>
				{/if}
				{#if notice}<div
						role="status"
						class="flex shrink-0 items-center gap-1 text-xs text-muted-foreground"
					>
						<span>{notice}</span>
						{#if keyFailure}<Button variant="outline" class="min-h-11" onclick={() => retryKeys++}>
								{m.assistant_help_retry()}
							</Button>{/if}
					</div>{/if}
				{#if details}
					{#if contextLabel}
						<span
							class="inline-flex w-fit max-w-full shrink-0 items-center rounded-full bg-muted text-sm"
							title={m.assistant_help_context({ label: contextLabel })}
						>
							<span class="sr-only">{m.assistant_help_context({ label: contextLabel })}</span>
							<span class="ps-3" aria-hidden="true">{contextLabel}</span>
							<button
								type="button"
								class="inline-flex size-11 shrink-0 items-center justify-center rounded-full text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none disabled:opacity-50"
								aria-label={m.assistant_help_removeContext()}
								title={m.assistant_help_removeContext()}
								disabled={pending || !!confirmCharge}
								onclick={() => (sendContext = false)}
							>
								<X class="size-4" aria-hidden="true" />
							</button>
						</span>
					{/if}
				{/if}
				{#if failure && !last}<p role="alert" class="text-destructive">{failure}</p>{/if}
				<form
					bind:this={form}
					class="shrink-0 rounded-2xl border bg-background p-2.5 focus-within:border-primary focus-within:ring-2 focus-within:ring-ring/40"
					onsubmit={submit}
				>
					<Label for={questionId} class="sr-only">{m.assistant_help_questionLabel()}</Label>
					<Textarea
						id={questionId}
						bind:value={question}
						rows={2}
						maxlength={MAX_QUESTION_LENGTH}
						placeholder={m.assistant_help_questionPlaceholder()}
						disabled={pending || !!confirmCharge}
						aria-describedby={question.length >= COUNTER_THRESHOLD
							? `${hintId} ${counterId}`
							: hintId}
						onkeydown={onKeydown}
						class="field-sizing-content max-h-[clamp(3rem,20dvh,9rem)] min-h-12 resize-none rounded-none border-0 bg-transparent p-1 shadow-none focus-visible:ring-0 focus-visible:ring-offset-0"
					/>
					{#if question.length >= COUNTER_THRESHOLD}
						<p id={counterId} class="px-1 text-end text-xs text-muted-foreground">
							{m.assistant_help_characterCount({
								count: question.length,
								max: MAX_QUESTION_LENGTH
							})}
						</p>
					{/if}

					{#if confirmCharge}
						<div class="space-y-2 py-2">
							<p class="text-sm" role="status">
								{confirmCharge.fundingSource === 'Workspace'
									? m.assistant_model_workspaceHint()
									: m.assistant_model_chargeHint()}
							</p>
							<div class="flex flex-wrap justify-end gap-1">
								<Button
									variant="ghost"
									class="min-h-11"
									bind:ref={confirmButton}
									onclick={() => {
										confirmCharge = undefined;
										focusInput();
									}}
								>
									{m.assistant_model_cancel()}
								</Button>
								<Button
									class="min-h-11"
									onclick={() => {
										const prompt = confirmCharge;
										if (!prompt || busy) return;
										if (!selection || !sameSelection(selection, prompt)) return;
										acknowledged = selection;
										confirmCharge = undefined;
										void send(prompt.question, prompt);
									}}
								>
									{confirmCharge.fundingSource === 'Workspace'
										? m.assistant_model_workspaceCharge()
										: m.assistant_model_charge()}
								</Button>
							</div>
						</div>
					{/if}
					<div class="mt-1 flex min-w-0 items-center gap-2">
						<AssistantModelPicker
							options={choices}
							index={modelIndex}
							{placeholder}
							{bound}
							{choose}
							{expensive}
							disabled={busy || loadingKeys || reloadRequired || !!confirmCharge}
						/>
						<div class="ms-auto shrink-0">
							{#if controller}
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
									disabled={!canAsk || !!confirmCharge || reloadRequired}
									aria-label={cooldown.active
										? m.common_waitSeconds({ seconds: cooldown.remaining })
										: m.assistant_help_ask()}
									title={m.assistant_help_ask()}
								>
									<ArrowUp class="size-5" aria-hidden="true" />
								</Button>
							{/if}
						</div>
					</div>
				</form>
			</div>
		{/if}
	</div>
</section>

<style>
	@container (height < 30rem) {
		.transcript {
			flex: none;
			min-height: 10rem;
			overflow: visible;
		}
	}
</style>
