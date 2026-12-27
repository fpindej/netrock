<script lang="ts">
	import {
		personalKeys,
		savePersonalKey,
		testPersonalKey,
		type ChatWorkspace
	} from './assistant-client';
	import ModelCostWarning from './ModelCostWarning.svelte';
	import { onMount, tick } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { KeyRound } from '@lucide/svelte';
	import { browserClient, getErrorCode, getErrorMessage } from '#lib/api';
	import type { components } from '#lib/api/v1';
	import * as Alert from '#lib/components/ui/alert';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		providers?: Record<string, string[]>;
		workspace?: ChatWorkspace;
	}
	let { providers = {}, workspace }: Props = $props();

	const emptyRevision = '00000000-0000-0000-0000-000000000000';
	const controller = new AbortController();
	const { signal } = controller;
	const isMounted = () => !signal.aborted;

	let inventory = $state<components['schemas']['AssistantPersonalKeysResponse']>();
	let failed = $state(false);
	let busy = $state(false);
	let testing = $state<string>();
	let editing = $state<string>();
	let removing = $state<string>();
	let apiKey = $state('');
	let input = $state<HTMLInputElement | null>(null);
	let cancel = $state<HTMLButtonElement | null>(null);
	let heading = $state<HTMLHeadingElement | null>(null);

	// Keep removed destinations visible for revocation, never for a new credential.
	let available = $derived(workspace && inventory?.allowed ? Object.keys(providers) : []);
	let names = $derived([
		...new Set([...available, ...(inventory?.keys.map((k) => k.provider) ?? [])])
	]);

	function reset() {
		testing = editing = removing = undefined;
		apiKey = '';
	}

	$effect(() => {
		if ((editing && !available.includes(editing)) || (testing && !available.includes(testing)))
			reset();
	});

	async function load() {
		failed = false;
		try {
			const { data, response } = await personalKeys(workspace, signal);
			if (!response.ok || !data) throw new Error();
			inventory = data;
		} catch {
			if (isMounted()) {
				inventory = undefined;
				failed = true;
			}
		}
	}

	onMount(() => {
		void load();
		window.addEventListener('offline', reset);
		return () => {
			window.removeEventListener('offline', reset);
			controller.abort();
			reset();
		};
	});

	async function start(name: string, remove: boolean) {
		reset();
		if (remove) removing = name;
		else editing = name;
		await tick();
		if (remove) cancel?.focus();
		else input?.focus();
	}

	async function finish() {
		reset();
		await tick();
		heading?.focus();
	}

	async function testKey(provider: string, model: string, personalKeyRevision: string) {
		if (
			busy ||
			!workspace ||
			testing !== provider ||
			!available.includes(provider) ||
			providers[provider]?.[0] !== model
		)
			return;
		busy = true;
		try {
			const { response, error } = await testPersonalKey(
				workspace,
				{ question: 'How do I open Settings?', locale: 'en', provider, model, personalKeyRevision },
				signal
			);
			if (!isMounted()) return;
			if (response.ok) toast.success(m.admin_assistant_tested());
			else toast.error(getErrorMessage(error, m.assistant_help_error()));
		} catch {
			if (isMounted()) toast.error(m.assistant_help_error());
		} finally {
			if (isMounted()) {
				busy = false;
				await finish();
				await refreshAll();
			}
		}
	}

	async function submit(name: string, revision?: string) {
		if (busy || !isMounted()) return;
		const revoke = removing === name && revision;
		if (!revoke && (editing !== name || !available.includes(name) || !apiKey.trim())) return;
		busy = true;
		try {
			const pending = revoke
				? browserClient.DELETE('/api/v1/assistant/personal-keys/{revision}', {
						params: { path: { revision: revoke } },
						signal
					})
				: workspace &&
					savePersonalKey(
						workspace,
						{ provider: name, apiKey: apiKey.trim(), revision: revision ?? emptyRevision },
						signal
					);
			reset();
			if (!pending) return;
			const { response, error } = await pending;
			if (!isMounted()) return;
			if (response.ok)
				toast.success(revoke ? m.assistant_keys_removed() : m.assistant_keys_saved());
			else
				toast.error(
					getErrorCode(error) === 'assistant_configuration_conflict'
						? m.error_assistant_configurationConflict()
						: m.assistant_keys_failure()
				);
		} catch {
			if (isMounted()) toast.error(m.assistant_keys_failure());
		} finally {
			reset();
			if (isMounted()) {
				await load();
				busy = false;
				if (isMounted()) {
					await finish();
					await refreshAll();
				}
			}
		}
	}
</script>

{#if failed || names.length || (!inventory && Object.keys(providers).length)}
	<Card.Root>
		<Card.Header>
			<Card.Title bind:ref={heading} tabindex={-1} class="flex items-center gap-2">
				<KeyRound class="size-4 shrink-0" aria-hidden="true" />
				{m.assistant_keys_title()}
			</Card.Title>
			<Card.Description>
				{workspace && inventory && !available.length
					? m.assistant_keys_disabled()
					: workspace
						? m.assistant_keys_workspace()
						: m.assistant_keys_description()}
			</Card.Description>
		</Card.Header>
		<Card.Content class="text-sm" aria-busy={busy}>
			{#if failed}
				<Alert.Root>
					<Alert.Description>
						{m.assistant_keys_loadError()}
						<Button variant="outline" class="h-11" onclick={load}>
							{m.assistant_help_retry()}
						</Button>
					</Alert.Description>
				</Alert.Root>
			{:else if !inventory}
				<p role="status">{m.assistant_keys_loading()}</p>
			{:else}
				<ul class="divide-y">
					{#each names as name (name)}
						{@const key = inventory.keys.find((k) => k.provider === name)}
						{@const canSave = available.includes(name)}
						{@const model = canSave && key?.usable ? providers[name]?.[0] : undefined}
						<li class="space-y-3 py-3 first:pt-0 last:pb-0" aria-label={name}>
							<div class="flex flex-wrap items-center justify-between gap-2">
								<div class="min-w-0 [overflow-wrap:anywhere]">
									<p class="font-medium">{name}</p>
									<p class="text-muted-foreground">
										{!key
											? m.assistant_keys_empty()
											: key.usable && canSave
												? m.assistant_keys_saved()
												: m.assistant_keys_unavailable()}
									</p>
								</div>
								{#if removing !== name && editing !== name && testing !== name}
									<div class="flex flex-wrap gap-2">
										{#if model}
											<Button
												class="h-11"
												variant="outline"
												disabled={busy}
												onclick={async () => {
													reset();
													testing = name;
													await tick();
													cancel?.focus();
												}}
											>
												{m.admin_assistant_test()}
											</Button>
										{/if}
										{#if canSave}
											<Button
												class="h-11"
												variant="secondary"
												disabled={busy}
												onclick={() => start(name, false)}
											>
												{key ? m.assistant_keys_replace() : m.assistant_keys_add()}
											</Button>
										{/if}
										{#if key}
											<Button
												class="h-11 text-destructive"
												variant="ghost"
												disabled={busy}
												onclick={() => start(name, true)}
											>
												{m.assistant_keys_remove()}
											</Button>
										{/if}
									</div>
								{/if}
							</div>
							{#if testing === name && model && key}
								<p class="[overflow-wrap:anywhere]">
									{m.assistant_keys_testConfirm({ provider: name, model })}
								</p>
								<ModelCostWarning {model} />
								<div class="flex flex-wrap gap-2">
									<Button
										bind:ref={cancel}
										variant="secondary"
										class="h-11"
										disabled={busy}
										onclick={finish}
									>
										{m.common_cancel()}
									</Button>
									<Button
										class="h-11"
										disabled={busy}
										onclick={() => testKey(name, model, key.revision)}
									>
										{m.assistant_keys_sendTest()}
									</Button>
								</div>
							{:else if removing === name && key}
								<p role="alert" class="[overflow-wrap:anywhere]">
									{m.assistant_keys_confirm({ provider: name })}
								</p>
								<div class="flex flex-wrap gap-2">
									<Button bind:ref={cancel} variant="secondary" class="h-11" onclick={finish}>
										{m.common_cancel()}
									</Button>
									<Button
										variant="destructive"
										class="h-11"
										onclick={() => submit(name, key.revision)}
									>
										{m.assistant_keys_remove()}
									</Button>
								</div>
							{:else if editing === name && canSave}
								<form
									class="space-y-3"
									onsubmit={(e) => {
										e.preventDefault();
										void submit(name, key?.revision);
									}}
								>
									<Label for="assistant-personal-key" class="[overflow-wrap:anywhere]">
										{m.admin_assistant_key({ provider: name })}
									</Label>
									<Input
										id="assistant-personal-key"
										bind:ref={input}
										type="password"
										autocomplete="new-password"
										bind:value={apiKey}
										class="h-11"
										required
										maxlength={4096}
									/>
									<div class="flex flex-wrap gap-2">
										<Button variant="secondary" class="h-11" onclick={finish}>
											{m.common_cancel()}
										</Button>
										<Button class="h-11" type="submit" disabled={!apiKey.trim()}>
											{m.admin_assistant_rotate()}
										</Button>
									</div>
								</form>
							{/if}
						</li>
					{/each}
				</ul>
			{/if}
		</Card.Content>
	</Card.Root>
{/if}
