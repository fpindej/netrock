<script lang="ts">
	import { onMount, tick, untrack } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, handleMutationError } from '#lib/api';
	import type { components } from '#lib/api/v1';
	import type { AssistantStatus } from '#lib/types';
	import { createCooldown } from '#lib/state';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import { ModelCostWarning } from '#lib/components/assistant';
	import * as m from '#lib/paraglide/messages';

	type Provider = components['schemas']['AssistantWorkspaceKeyResponse'];
	type Action =
		{ key: Provider; kind: 'save' | 'revoke' } | { key: Provider; kind: 'test'; model: string };
	let {
		tenantId,
		membershipId,
		status
	}: { tenantId: string; membershipId: string; status?: AssistantStatus | null } = $props();
	// The route keys this form by both identifiers. Never send a draft under replacement props.
	const original = untrack(() => ({ tenantId, membershipId }));
	const params = { path: { tenantId: original.tenantId } };
	const controller = new AbortController();
	const { signal } = controller;
	const mounted = () => !signal.aborted;
	const cooldown = createCooldown();
	const path = '/api/v1/t/{tenantId}/assistant/workspace-keys';
	let providers = $state<Provider[]>();
	let failed = $state(false);
	let busy = $state(false);
	let action = $state<Action>();
	let secret = $state('');
	let invalid = $derived(!/^[!-~]{1,4096}$/.test(secret));
	let heading = $state<HTMLHeadingElement | null>(null);
	let input = $state<HTMLInputElement | null>(null);
	let cancel = $state<HTMLButtonElement | null>(null);
	let active = $derived(
		mounted() && original.tenantId === tenantId && original.membershipId === membershipId
	);
	let blocked = $derived(busy || cooldown.active || !active);

	function testModel(key: Provider) {
		if (
			!key.usable ||
			!status?.isAvailable ||
			status.membershipId !== membershipId ||
			status.workspaceKeyRevisions?.[key.provider] !== key.revision
		)
			return;
		const models = status.workspaceModels?.[key.provider];
		return (
			models?.find(
				(model) =>
					!status.premiumModels?.[key.provider]?.includes(model) &&
					!status.restrictedModels?.[key.provider]?.includes(model)
			) ?? models?.[0]
		);
	}

	function clear() {
		secret = '';
		action = undefined;
	}

	$effect(() => {
		if (!active || (action?.kind === 'test' && action.model !== testModel(action.key))) clear();
	});

	async function load() {
		failed = false;
		try {
			const { response, data } = await browserClient.GET(path, {
				params,
				signal,
				cache: 'no-store'
			});
			if (!response.ok || !data || data.membershipId !== original.membershipId) throw new Error();
			if (mounted() && active) providers = data.providers;
		} catch {
			if (mounted()) {
				providers = undefined;
				failed = true;
			}
		}
	}

	onMount(() => {
		void load();
		window.addEventListener('offline', clear);
		return () => {
			window.removeEventListener('offline', clear);
			controller.abort();
			clear();
		};
	});

	async function select(next?: Action) {
		clear();
		action = next;
		await tick();
		(next ? (next.kind === 'save' ? input : cancel) : heading)?.focus();
	}

	async function submit(event: SubmitEvent) {
		event.preventDefault();
		if (!action || blocked || !mounted()) return;
		const { key, kind } = action;
		const body = {
			expectedMembershipId: original.membershipId,
			expectedRevision: key.revision,
			provider: key.provider
		};
		if (kind === 'test' && action.model !== testModel(key)) return;
		if (kind === 'save' && (!key.canSave || invalid)) return;
		busy = true;
		try {
			const request =
				kind === 'test'
					? browserClient.POST('/api/v1/t/{tenantId}/assistant/workspace-keys/test', {
							params,
							signal,
							body: { ...body, model: action.model, confirmBillable: true }
						})
					: browserClient.PUT(path, {
							params,
							signal,
							body: {
								...body,
								revoke: kind === 'revoke',
								...(kind === 'save' ? { apiKey: secret } : {})
							}
						});
			clear();
			const { response, error } = await request;
			if (!mounted() || !active) return;
			if (response.ok)
				toast.success(
					kind === 'test'
						? m.admin_assistant_tested()
						: kind === 'revoke'
							? m.workspace_keys_removed()
							: m.workspace_keys_saved()
				);
			else handleMutationError(response, error, { cooldown, fallback: m.workspace_keys_failed() });
		} catch {
			if (mounted()) toast.error(m.workspace_keys_failed());
		} finally {
			clear();
			if (mounted() && active) {
				try {
					await refreshAll();
				} finally {
					if (mounted()) await load();
					busy = false;
					if (mounted()) await select();
				}
			}
		}
	}
</script>

<Card.Root class="max-w-6xl min-w-0">
	<Card.Header>
		<Card.Title bind:ref={heading} tabindex={-1}>{m.workspace_keys_title()}</Card.Title>
		<Card.Description>{m.workspace_keys_hint()}</Card.Description>
	</Card.Header>
	<Card.Content class="text-sm" aria-busy={busy}>
		{#if failed}
			<p role="alert">{m.workspace_keys_loadError()}</p>
			<Button class="mt-2 min-h-11" variant="outline" onclick={load}>{m.error_tryAgain()}</Button>
		{:else if !providers}
			<p role="status">{m.workspace_keys_loading()}</p>
		{:else}
			{#if !providers.some((key) => key.canSave)}
				<p class="text-muted-foreground">{m.workspace_keys_disabled()}</p>
			{/if}
			<ul class="divide-y">
				{#each providers.filter((key) => key.canSave || key.hasKey) as key (key.provider)}
					{@const model = testModel(key)}
					<li class="space-y-3 py-3 last:pb-0" aria-label={key.provider}>
						<div class="flex flex-wrap items-center justify-between gap-2">
							<div class="min-w-0 [overflow-wrap:anywhere]">
								<p class="font-medium">{key.provider}</p>
								<p class="text-muted-foreground">
									{!key.hasKey
										? m.workspace_keys_empty()
										: !key.usable
											? m.assistant_keys_unavailable()
											: model
												? m.assistant_keys_saved()
												: m.workspace_keys_inactive()}
								</p>
							</div>
							{#if action?.key.provider !== key.provider}
								<div class="flex flex-wrap gap-2">
									{#if model}
										<Button
											variant="outline"
											class="min-h-11"
											disabled={blocked}
											onclick={() => select({ key, kind: 'test', model })}
										>
											{m.admin_assistant_test()}
										</Button>
									{/if}
									{#if key.canSave}
										<Button
											variant="secondary"
											class="min-h-11"
											disabled={blocked}
											onclick={() => select({ key, kind: 'save' })}
										>
											{key.hasKey ? m.assistant_keys_replace() : m.assistant_keys_add()}
										</Button>
									{/if}
									{#if key.hasKey}
										<Button
											variant="ghost"
											class="min-h-11"
											disabled={blocked}
											onclick={() => select({ key, kind: 'revoke' })}
										>
											{m.assistant_keys_remove()}
										</Button>
									{/if}
								</div>
							{/if}
						</div>
						{#if action?.key.provider === key.provider}
							<form class="space-y-3 [overflow-wrap:anywhere]" onsubmit={submit} autocomplete="off">
								{#if action.kind === 'save'}
									<Label for="workspace-api-key">
										{m.admin_assistant_key({ provider: key.provider })}
									</Label>
									<Input
										id="workspace-api-key"
										type="password"
										maxlength={4096}
										required
										autocomplete="new-password"
										bind:ref={input}
										bind:value={secret}
										aria-invalid={!!secret && invalid}
										aria-describedby="workspace-save-hint"
									/>
									<p id="workspace-save-hint" class="text-muted-foreground">
										{secret && invalid ? m.workspace_keys_invalid() : m.workspace_keys_saveHint()}
									</p>
								{:else if action.kind === 'test'}
									<p>{m.workspace_keys_test({ provider: key.provider, model: action.model })}</p>
									<ModelCostWarning model={action.model} />
								{:else}
									<p>{m.workspace_keys_remove({ provider: key.provider })}</p>
								{/if}
								<div class="flex flex-wrap gap-2">
									<Button
										type="button"
										bind:ref={cancel}
										variant="outline"
										class="min-h-11"
										onclick={() => select()}
									>
										{m.assistant_chat_cancel()}
									</Button>
									<Button
										type="submit"
										class="min-h-11"
										variant={action.kind === 'revoke' ? 'destructive' : 'secondary'}
										disabled={blocked || (action.kind === 'save' && invalid)}
									>
										{action.kind === 'test'
											? m.assistant_keys_sendTest()
											: action.kind === 'revoke'
												? m.admin_assistant_revoke()
												: key.hasKey
													? m.assistant_keys_replace()
													: m.admin_assistant_rotate()}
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
