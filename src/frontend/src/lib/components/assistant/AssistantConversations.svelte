<script lang="ts">
	import { onMount } from 'svelte';
	import { browserClient, getErrorMessage } from '#lib/api';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Pencil, Trash2, Plus, MessageSquare, Clock3 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { getLocale } from '#lib/paraglide/runtime';
	import type { AssistantConversation } from '#lib/types';
	import type { components } from '#lib/api/v1';
	type Summary = components['schemas']['AssistantConversationSummaryResponse'];
	let {
		current,
		select,
		verify
	}: {
		current?: string;
		select: (chat?: AssistantConversation) => void;
		verify?: () => Promise<boolean>;
	} = $props();
	const list = '/api/v1/assistant/conversations';
	const detail = '/api/v1/assistant/conversations/{id}';
	const controller = new AbortController();
	const { signal } = controller;
	let saved = $state<components['schemas']['AssistantHistoryResponse']>();
	let editing = $state<string>();
	let removing = $state<string>();
	let title = $state('');
	let busy = $state(false);
	let failure = $state('');
	async function run(task: () => Promise<void>) {
		if (busy) return;
		busy = true;
		failure = '';
		try {
			if (verify && !(await verify())) return;
			signal.throwIfAborted();
			await task();
		} catch (error) {
			if (!signal.aborted) failure = getErrorMessage(error, m.assistant_chat_failed());
		} finally {
			busy = false;
		}
	}
	async function load() {
		const { data, error } = await browserClient.GET(list, { signal, cache: 'no-store' });
		if (!data) throw error;
		saved = data;
	}
	async function open(id?: string) {
		const { data, error } = id
			? await browserClient.GET(detail, { params: { path: { id } }, signal, cache: 'no-store' })
			: await browserClient.POST(list, { signal });
		if (!data) throw error;
		signal.throwIfAborted();
		select(data);
	}
	async function change(row: Summary, remove: boolean) {
		const params = { path: { id: row.id } };
		const result = remove
			? await browserClient.DELETE(detail, { params, signal })
			: await browserClient.PATCH(detail, { params, signal, body: { title: title.trim() } });
		if (!result.response.ok) throw result.error;
		signal.throwIfAborted();
		editing = removing = undefined;
		if (remove && row.id === current) {
			select();
			return;
		}
		await load();
	}
	onMount(() => {
		void run(load);
		return () => controller.abort();
	});
</script>

<div class="min-h-0 flex-1 space-y-3 overflow-y-auto pe-1">
	<div class="flex flex-wrap gap-2">
		<Button class="min-h-11" disabled={busy || !saved} onclick={() => run(() => open())}>
			<Plus />{m.assistant_chat_new()}
		</Button>
		<Button variant="outline" class="min-h-11" disabled={busy} onclick={() => select()}>
			<Clock3 />{m.assistant_chat_temporary()}
		</Button>
	</div>
	{#if failure}<p role="alert" class="text-destructive">{failure}</p>
		<Button variant="outline" disabled={busy} onclick={() => run(load)}>
			{m.assistant_help_retry()}
		</Button>{/if}
	{#if saved}
		<p class="text-sm leading-relaxed text-muted-foreground">
			{m.assistant_chat_retention({ days: saved.retentionDays })}
		</p>
		<ul class="divide-y">
			{#each saved.conversations as row (row.id)}
				{@const name = row.title || m.assistant_chat_untitled()}
				<li class="py-2">
					{#if editing === row.id}
						<form
							class="space-y-2"
							onsubmit={(e) => {
								e.preventDefault();
								void run(() => change(row, false));
							}}
						>
							<Input
								class="h-11"
								aria-label={m.assistant_chat_rename({ name })}
								bind:value={title}
								maxlength={100}
							/>
							<Button type="submit" class="min-h-11" disabled={busy || !title.trim()}>
								{m.assistant_chat_save()}
							</Button>
							<Button
								type="button"
								class="min-h-11"
								variant="ghost"
								disabled={busy}
								onclick={() => (editing = undefined)}
							>
								{m.assistant_chat_cancel()}
							</Button>
						</form>
					{:else if removing === row.id}
						<p class="mb-2 [overflow-wrap:anywhere]">{m.assistant_chat_confirm({ name })}</p>
						<Button
							variant="destructive"
							class="min-h-11"
							disabled={busy}
							onclick={() => run(() => change(row, true))}
						>
							{m.assistant_chat_delete()}
						</Button>
						<Button
							variant="ghost"
							class="min-h-11"
							disabled={busy}
							onclick={() => (removing = undefined)}
						>
							{m.assistant_chat_cancel()}
						</Button>
					{:else}
						<div class="flex items-center gap-1">
							<button
								class="flex min-h-14 min-w-0 flex-1 items-center gap-2 rounded-lg px-2 text-start hover:bg-muted focus-visible:ring-2 focus-visible:ring-ring aria-current:bg-muted"
								aria-current={row.id === current ? 'true' : undefined}
								disabled={busy}
								onclick={() => run(() => open(row.id))}
							>
								<MessageSquare class="size-4 shrink-0 text-primary" /><span class="min-w-0">
									<span class="block truncate font-medium">{name}</span><span
										class="block truncate text-xs text-muted-foreground"
									>
										{new Date(row.updatedAt).toLocaleDateString(getLocale())} · {row.model ??
											m.assistant_chat_untitled()}
									</span>
								</span>
							</button>
							<Button
								size="icon"
								class="size-11"
								variant="ghost"
								aria-label={m.assistant_chat_rename({ name })}
								disabled={busy}
								onclick={() => {
									removing = undefined;
									editing = row.id;
									title = row.title;
								}}
							>
								<Pencil />
							</Button>
							<Button
								size="icon"
								class="size-11"
								variant="ghost"
								aria-label={m.assistant_chat_remove({ name })}
								disabled={busy}
								onclick={() => {
									editing = undefined;
									removing = row.id;
								}}
							>
								<Trash2 />
							</Button>
						</div>
					{/if}
				</li>
			{:else}<li class="rounded-xl border border-dashed p-5 text-center text-muted-foreground">
					{m.assistant_chat_empty()}
				</li>
			{/each}
		</ul>
	{/if}
</div>
