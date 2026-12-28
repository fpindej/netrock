<script lang="ts">
	import { onMount, tick, untrack } from 'svelte';
	import { conversations, type ChatWorkspace } from './assistant-client';
	import { modelName } from './assistant-models';
	import { getErrorMessage } from '#lib/api';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Pencil, Trash2, Plus, MessageSquare, Clock3 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { getLocale } from '#lib/paraglide/runtime';
	import type { AssistantConversation } from '#lib/types';
	import type { components } from '#lib/api/v1';
	type Summary = components['schemas']['AssistantConversationSummaryResponse'];
	interface Props {
		workspace: ChatWorkspace;
		current?: string;
		select: (chat?: AssistantConversation, deleted?: boolean) => void;
		verify?: () => Promise<boolean>;
		onDenied?: () => void;
		onDelete?: (id: string) => void;
		busy?: boolean;
		disabled?: boolean;
		retention?: number;
		resume?: boolean;
	}
	let {
		workspace,
		current,
		select,
		verify,
		onDenied,
		onDelete,
		busy = $bindable(false),
		disabled = false,
		retention = $bindable(),
		resume = false
	}: Props = $props();
	const controller = new AbortController();
	const { signal } = controller;
	const api = conversations(
		untrack(() => workspace),
		signal
	);
	let saved = $state<components['schemas']['AssistantHistoryResponse']>();
	const uid = $props.id();
	let action = $state<{ id: string; kind: 'rename' | 'delete' }>();
	let input = $state<HTMLInputElement | null>(null);
	let cancel = $state<HTMLButtonElement | null>(null);
	let title = $state('');
	let search = $state('');
	const searchable = $derived((saved?.conversations.length ?? 0) > 6);
	const rows = $derived.by(() => {
		const query = searchable ? search.trim().toLocaleLowerCase(getLocale()) : '';
		const all = saved?.conversations ?? [];
		return query
			? all.filter((row) =>
					(row.title || m.assistant_chat_untitled()).toLocaleLowerCase(getLocale()).includes(query)
				)
			: all;
	});
	let loading = $state(false);
	const blocked = $derived(busy || loading || disabled);
	let failure = $state('');
	async function begin(row: Summary, kind: 'rename' | 'delete') {
		action = { id: row.id, kind };
		title = row.title;
		await tick();
		if (kind === 'rename') input?.focus();
		else cancel?.focus();
	}

	async function dismiss() {
		const previous = action;
		action = undefined;
		await tick();
		if (previous) document.getElementById(`${uid}-${previous.kind}-${previous.id}`)?.focus();
	}

	async function run(task: () => Promise<void>) {
		if (busy || loading) return;
		// Loading recents in the sidebar must not block a temporary question.
		if (task === load) loading = true;
		else busy = true;
		failure = '';
		try {
			if (verify && !(await verify())) return;
			signal.throwIfAborted();
			await task();
		} catch (error) {
			if (!signal.aborted) failure = getErrorMessage(error, m.assistant_chat_failed());
		} finally {
			if (!signal.aborted) {
				loading = false;
				busy = false;
			}
		}
	}
	async function accepted(response: Response) {
		signal.throwIfAborted();
		if ([401, 403].includes(response.status)) {
			onDenied?.();
			return false;
		}
		if (verify && !(await verify())) return false;
		signal.throwIfAborted();
		return true;
	}
	async function load() {
		const { data, error, response } = await api.list();
		if (!(await accepted(response))) return;
		if (!data) throw error;
		saved = data;
		retention = data.retentionDays;
	}
	async function open(id?: string) {
		const { data, error, response } = id ? await api.get(id) : await api.create();
		if (!(await accepted(response))) return;
		if (!data || (id && data.id !== id)) throw error;
		signal.throwIfAborted();
		if (disabled) {
			// Creation already committed. Keep it discoverable without taking focus.
			if (!id) await load();
			return;
		}
		select(data);
	}
	async function change(row: Summary, remove: boolean) {
		await run(async () => {
			const result = remove ? await api.remove(row.id) : await api.rename(row.id, title.trim());
			if (!(await accepted(result.response))) return;
			if (!result.response.ok) throw result.error;
			signal.throwIfAborted();
			action = undefined;
			if (remove) onDelete?.(row.id);
			if (remove && row.id === current) {
				select(undefined, true);
				return;
			}
			await load();
		});
		await tick();
		// Avoid taking focus back from a user who has moved on during a request.
		if (signal.aborted || document.activeElement !== document.body) return;
		if (action) {
			if (remove) cancel?.focus();
			else input?.focus();
		} else {
			const rename = document.getElementById(`${uid}-rename-${row.id}`);
			(rename ?? document.getElementById(`${uid}-new`))?.focus();
		}
	}
	let list = $state<HTMLDivElement>();
	onMount(() => {
		list?.addEventListener(
			'keydown',
			(event) => {
				if (event.key !== 'Escape' || event.isComposing || event.defaultPrevented) return;
				if (!action) {
					if (searchable && search) {
						event.preventDefault();
						search = '';
					}
					return;
				}
				event.preventDefault();
				if (!busy) void dismiss();
			},
			{ signal }
		);
		void run(load);
		return () => {
			controller.abort();
			busy = false;
		};
	});
</script>

<div
	class="min-h-0 flex-1 space-y-3 overflow-y-auto overscroll-contain pe-1"
	bind:this={list}
	aria-busy={busy || loading}
>
	<div class="flex flex-col gap-1">
		<Button
			id={`${uid}-new`}
			variant="outline"
			class="min-h-11 whitespace-normal"
			disabled={blocked || !saved}
			onclick={() => run(() => open())}
		>
			<Plus />{m.assistant_chat_new()}
		</Button>
		{#if current}<Button
				variant="ghost"
				class="min-h-11 whitespace-normal"
				disabled={blocked}
				onclick={() => select()}
			>
				<Clock3 />{resume ? m.assistant_chat_resume() : m.assistant_chat_temporary()}
			</Button>{/if}
	</div>
	{#if failure}<p role="alert" class="text-destructive">{failure}</p>
		<Button variant="outline" class="min-h-11" disabled={blocked} onclick={() => run(load)}>
			{m.assistant_help_retry()}
		</Button>{/if}
	{#if saved}
		<p class="text-xs leading-relaxed text-muted-foreground">
			{m.assistant_chat_retention({ days: saved.retentionDays })}
		</p>
		<h3 class="font-semibold">{m.assistant_chat_recent()}</h3>
		{#if searchable}
			<Input
				type="search"
				class="min-h-11"
				aria-label={m.assistant_chat_search()}
				placeholder={m.assistant_chat_search()}
				disabled={!!action}
				bind:value={search}
			/>
		{/if}
		<ul class="divide-y">
			{#each rows as row (row.id)}
				{@const name = row.title || m.assistant_chat_untitled()}
				<li class="py-2">
					{#if action?.id === row.id && action.kind === 'rename'}
						<form
							class="space-y-2"
							onsubmit={(e) => {
								e.preventDefault();
								void change(row, false);
							}}
						>
							<Input
								bind:ref={input}
								class="h-11"
								aria-label={m.assistant_chat_rename({ name })}
								bind:value={title}
								maxlength={100}
							/>
							<Button type="submit" class="min-h-11" disabled={blocked || !title.trim()}>
								{m.assistant_chat_save()}
							</Button>
							<Button
								type="button"
								class="min-h-11"
								variant="ghost"
								disabled={blocked}
								onclick={dismiss}
							>
								{m.assistant_chat_cancel()}
							</Button>
						</form>
					{:else if action?.id === row.id && action.kind === 'delete'}
						<p class="mb-2 [overflow-wrap:anywhere]">{m.assistant_chat_confirm({ name })}</p>
						<Button
							variant="destructive"
							class="min-h-11"
							disabled={blocked}
							onclick={() => change(row, true)}
						>
							{m.assistant_chat_delete()}
						</Button>
						<Button
							variant="ghost"
							class="min-h-11"
							disabled={blocked}
							bind:ref={cancel}
							onclick={dismiss}
						>
							{m.assistant_chat_cancel()}
						</Button>
					{:else}
						<div class="flex items-center gap-1">
							<button
								class="flex min-h-14 min-w-0 flex-1 items-center gap-2 rounded-lg px-2 text-start hover:bg-muted focus-visible:ring-2 focus-visible:ring-ring aria-current:bg-muted"
								aria-current={row.id === current ? 'true' : undefined}
								disabled={blocked}
								onclick={() => run(() => open(row.id))}
							>
								<MessageSquare class="size-4 shrink-0 text-primary" /><span class="min-w-0">
									<span class="line-clamp-2 font-medium wrap-anywhere">{name}</span><span
										class="block truncate text-xs text-muted-foreground"
									>
										{new Date(row.updatedAt).toLocaleDateString(getLocale())} · {row.model
											? modelName(row.model)
											: m.assistant_chat_untitled()}
									</span>
								</span>
							</button>
							<Button
								size="icon"
								class="size-11"
								variant="ghost"
								aria-label={m.assistant_chat_rename({ name })}
								disabled={blocked}
								id={`${uid}-rename-${row.id}`}
								onclick={() => begin(row, 'rename')}
							>
								<Pencil />
							</Button>
							<Button
								size="icon"
								class="size-11"
								variant="ghost"
								aria-label={m.assistant_chat_remove({ name })}
								disabled={blocked}
								id={`${uid}-delete-${row.id}`}
								onclick={() => begin(row, 'delete')}
							>
								<Trash2 />
							</Button>
						</div>
					{/if}
				</li>
			{:else}<li class="rounded-xl border border-dashed p-5 text-center text-muted-foreground">
					{saved.conversations.length ? m.assistant_chat_noResults() : m.assistant_chat_empty()}
				</li>
			{/each}
		</ul>
	{/if}
</div>
