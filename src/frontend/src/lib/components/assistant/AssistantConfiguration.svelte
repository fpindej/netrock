<script lang="ts">
	import ModelCostWarning from './ModelCostWarning.svelte';
	import { Permissions } from '#lib/utils/permissions.ts';
	import { tick, untrack } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, getErrorMessage } from '#lib/api';
	import { PageHeader, WorkspaceGrid } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import * as Select from '#lib/components/ui/select';
	import { Input } from '#lib/components/ui/input';
	import { Button } from '#lib/components/ui/button';
	import { Switch } from '#lib/components/ui/switch';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import * as m from '#lib/paraglide/messages';
	import type { AssistantSettings } from '#lib/types';
	import type { components } from '#lib/api/v1';
	import AssistantSwitchCard from './AssistantSwitchCard.svelte';

	interface Props {
		settings: AssistantSettings;
		config: NonNullable<AssistantSettings['configuration']>;
	}
	let { settings, config }: Props = $props();
	// The parent remounts on each saved revision. Never carry a draft key to another provider.
	const saved = untrack(() => config);
	let provider = $state(saved.provider);
	let model = $state(saved.selectedModel ?? '');
	let apiKey = $state('');
	let userLimit = $state(saved.userLimit);
	let deploymentLimit = $state(saved.deploymentLimit);
	const uid = $props.id();
	let confirming = $state<string>();
	let cancel = $state<HTMLButtonElement | null>(null);
	let busy = $state(false);
	let names = $derived(Object.keys(config.providers));
	let models = $derived(names.includes(provider) ? (config.providers[provider] ?? []) : []);
	let grants = $derived(config.modelGrants?.[provider]?.[model] ?? []);
	let valid = $derived(models.includes(model));
	let changed = $derived(provider !== config.provider || model !== (config.selectedModel ?? ''));
	// The first credential and its exact destination can be saved atomically.
	let firstConnection = $derived(
		settings.availability !== 'DisabledByEnvironment' &&
			names.length > 0 &&
			!config.provider &&
			!config.hasKey &&
			!config.keyProviders?.length
	);
	let setup = $derived(
		firstConnection &&
			!settings.isEnabled &&
			!config.personalKeysEnabled &&
			!config.workspaceKeysAllowed
	);
	let policyLocked = $derived(!config.canEnablePersonalKeys && !config.personalKeysEnabled);
	let pendingEdits = $derived(
		!!apiKey ||
			!!confirming ||
			userLimit !== config.userLimit ||
			deploymentLimit !== config.deploymentLimit ||
			changed
	);
	let keyProvider = $derived(firstConnection ? provider : config.provider);
	let canSaveKey = $derived(
		valid && (firstConnection || !changed) && settings.availability !== 'DisabledByEnvironment'
	);

	async function reviewRevocation(name: string) {
		apiKey = '';
		confirming = name;
		await tick();
		cancel?.focus();
	}

	async function cancelRevocation() {
		const name = confirming;
		confirming = undefined;
		await tick();
		document.getElementById(`${uid}-revoke-${name}`)?.focus();
	}

	function choose(name: string) {
		provider = name;
		model = config.providers[name]?.[0] ?? '';
		apiKey = '';
		confirming = undefined;
	}

	async function submit(update?: components['schemas']['UpdateAssistantConfigurationRequest']) {
		if (busy) return;
		const savingFirst = setup && !!update?.apiKey;
		let savedFirst = false;
		busy = true;
		apiKey = '';
		confirming = undefined;
		try {
			const { response, error } = update
				? await browserClient.PUT('/api/v1/admin/assistant/configuration', {
						body: { ...update, revision: config.revision }
					})
				: await browserClient.POST('/api/v1/admin/assistant/test');
			if (response.ok) {
				savedFirst = savingFirst;
				toast.success(update ? m.admin_assistant_saved() : m.admin_assistant_tested());
			} else toast.error(getErrorMessage(error, m.admin_assistant_failed()));
		} catch {
			toast.error(m.admin_assistant_failed());
		} finally {
			busy = false;
			await refreshAll();
			if (update?.personalKeysEnabled !== undefined && document.activeElement === document.body) {
				document.getElementById('assistant-personal-keys')?.focus();
			}
			if (savedFirst && document.activeElement === document.body) {
				document.getElementById('assistant-switch')?.focus();
			}
			if (update?.revoke && document.activeElement === document.body) {
				document.getElementById('assistant-credentials-heading')?.focus();
			}
		}
	}
</script>

<WorkspaceGrid
	pairedRows
	alignPanels={!setup}
	primary={setup ? connection : activation}
	secondary={setup ? limits : connection}
	belowPrimary={firstConnection ? undefined : credentials}
	belowSecondary={setup ? undefined : limits}
>
	{#snippet header()}
		<PageHeader title={m.admin_assistant_title()} description={m.admin_assistant_description()} />
	{/snippet}
</WorkspaceGrid>
{#snippet activation()}<AssistantSwitchCard {settings} />{/snippet}
{#snippet connection()}
	<Card.Root class="min-w-0">
		<Card.Header>
			<Card.Title>
				{setup
					? m.admin_assistant_setupTitle()
					: firstConnection
						? m.admin_assistant_sharedTitle()
						: m.admin_assistant_connection()}
			</Card.Title>
			<Card.Description>
				{setup
					? m.admin_assistant_setupHint()
					: firstConnection
						? config.personalKeysEnabled || config.workspaceKeysAllowed
							? m.admin_assistant_sharedHint()
							: m.admin_assistant_status_notConfigured()
						: m.admin_assistant_policy({ seconds: config.timeoutSeconds })}
			</Card.Description>
		</Card.Header>
		<Card.Content class="space-y-4 text-sm">
			{#if names.length}
				<div
					class={firstConnection && !provider
						? 'grid gap-3'
						: 'grid gap-3 @min-[54rem]:grid-cols-2'}
				>
					<div class="min-w-0 space-y-2">
						<Label for="assistant-provider">{m.admin_assistant_provider()}</Label>
						<Select.Root type="single" value={provider} onValueChange={choose} disabled={busy}>
							<Select.Trigger
								id="assistant-provider"
								class="h-auto min-h-11 gap-2 text-left [&>span]:line-clamp-none"
							>
								<span class="min-w-0 [overflow-wrap:anywhere]">
									{provider || m.admin_assistant_chooseProvider()}
								</span>
							</Select.Trigger>
							<Select.Content>
								{#each names as name (name)}<Select.Item class="min-h-11 break-all" value={name}>
										{name}
									</Select.Item>{/each}
							</Select.Content>
						</Select.Root>
					</div>
					{#if !firstConnection || provider}<div class="min-w-0 space-y-2">
							<Label for="assistant-model">{m.admin_assistant_modelLabel()}</Label>
							<Select.Root type="single" bind:value={model} disabled={busy || !models.length}>
								<Select.Trigger
									id="assistant-model"
									class="h-auto min-h-11 gap-2 text-left [&>span]:line-clamp-none"
								>
									<span class="min-w-0 [overflow-wrap:anywhere]">
										{model || m.admin_assistant_chooseModel()}
									</span>
								</Select.Trigger>
								<Select.Content>
									{#each models as id (id)}<Select.Item class="min-h-11 break-all" value={id}>
											{id}
										</Select.Item>{/each}
								</Select.Content>
							</Select.Root>
						</div>{/if}
				</div>
				<ModelCostWarning {model} />
				{#if firstConnection && valid}{@render keyForm()}{:else if firstConnection && provider}{@render cancelSetup()}{/if}
				{#if valid && config.modelGrants && (!setup || grants.length)}
					<p class="[overflow-wrap:anywhere] text-muted-foreground">
						{m.admin_assistant_requires({
							grants: [Permissions.Assistant.Use, ...grants].join(' + ')
						})}
					</p>
				{/if}
				{#if config.hasKey && provider !== config.provider}<p class="text-muted-foreground">
						{m.admin_assistant_changeWarning()}
					</p>{/if}
				{#if !firstConnection}
					<div class="flex flex-wrap gap-2">
						<Button
							class="h-11"
							disabled={busy || !valid || !changed}
							onclick={() => submit({ provider, model })}
						>
							{m.admin_assistant_saveConnection()}
						</Button>
						<Button
							class="h-11"
							variant="secondary"
							disabled={busy || changed || !config.hasKey || settings.availability !== 'Available'}
							onclick={() => submit()}
						>
							{m.admin_assistant_test()}
						</Button>
					</div>{/if}
			{:else}<p>{m.admin_assistant_empty()}</p>{/if}
		</Card.Content>
	</Card.Root>
{/snippet}

{#snippet cancelSetup()}
	<Button
		type="button"
		class="h-11"
		variant="outline"
		disabled={busy}
		onclick={() => {
			choose('');
			document.getElementById('assistant-provider')?.focus();
		}}
	>
		{m.common_cancel()}
	</Button>
{/snippet}

{#snippet keyForm()}
	<form
		class="space-y-4"
		onsubmit={(e) => {
			e.preventDefault();
			if (canSaveKey && apiKey.trim()) {
				void submit(
					firstConnection ? { provider, model, apiKey: apiKey.trim() } : { apiKey: apiKey.trim() }
				);
			}
		}}
	>
		<div class="space-y-2">
			<Label class="[overflow-wrap:anywhere]" for="assistant-key">
				{keyProvider
					? m.admin_assistant_key({ provider: keyProvider })
					: m.admin_assistant_apiKey()}
			</Label>
			<Input
				class="h-11"
				id="assistant-key"
				aria-describedby={firstConnection ? 'assistant-key-hint' : undefined}
				type="password"
				autocomplete="new-password"
				maxlength={4096}
				required
				disabled={busy || !canSaveKey}
				bind:value={apiKey}
			/>
			{#if firstConnection}<p id="assistant-key-hint" class="text-sm text-muted-foreground">
					{settings.isEnabled ? m.admin_assistant_sharedLive() : m.admin_assistant_firstKey()}
				</p>{/if}
		</div>
		<div class="flex flex-wrap gap-2">
			<Button
				class="h-11"
				type="submit"
				variant={firstConnection ? 'default' : 'secondary'}
				disabled={busy || !canSaveKey || !apiKey.trim()}
			>
				{firstConnection ? m.admin_assistant_saveFirst() : m.admin_assistant_rotate()}
			</Button>
			{#if firstConnection}{@render cancelSetup()}{/if}
			{#if config.canRestoreEnvironmentKey}
				<Button
					variant="secondary"
					class="h-11"
					disabled={busy || changed}
					onclick={() => submit({ useEnvironmentKey: true })}
				>
					{m.admin_assistant_restoreKey()}
				</Button>
			{/if}
			{#if config.hasKey || config.keyProviders?.includes(config.provider)}<Button
					class="h-11"
					variant="ghost"
					disabled={busy || changed}
					id={`${uid}-revoke-${config.provider}`}
					onclick={() => reviewRevocation(config.provider)}
				>
					{m.admin_assistant_revoke()}
				</Button>{/if}
		</div>
	</form>
{/snippet}
{#snippet credentials()}
	<Card.Root>
		<Card.Header>
			<Card.Title id="assistant-credentials-heading" tabindex={-1}>
				{m.admin_assistant_credentials()}
			</Card.Title>
			<Card.Description>
				{config.hasKey ? m.admin_assistant_hasKey() : m.admin_assistant_noKey()}
			</Card.Description>
		</Card.Header>
		<Card.Content>
			{#if confirming}
				<p class="mb-4 text-sm [overflow-wrap:anywhere]" role="alert">
					{m.admin_assistant_confirm({ provider: confirming })}
				</p>
				<div class="flex flex-wrap gap-2">
					<Button variant="secondary" class="h-11" bind:ref={cancel} onclick={cancelRevocation}>
						{m.common_cancel()}
					</Button>
					<Button
						variant="destructive"
						class="h-11"
						onclick={() =>
							submit({
								revoke: true,
								provider: confirming === config.provider ? undefined : confirming
							})}
					>
						{m.admin_assistant_revoke()}
					</Button>
				</div>
			{:else}
				{@render keyForm()}
				{#each config.keyProviders?.filter((name) => name !== config.provider) ?? [] as name (name)}
					<div class="mt-4 flex flex-wrap items-center justify-between gap-2 border-t pt-3 text-sm">
						<span class="min-w-0 [overflow-wrap:anywhere]">
							{m.admin_assistant_retained({ provider: name })}
						</span>
						<Button
							variant="ghost"
							class="min-h-11"
							disabled={busy || changed}
							aria-label={m.admin_assistant_revokeNamed({ provider: name })}
							id={`${uid}-revoke-${name}`}
							onclick={() => reviewRevocation(name)}
						>
							{m.admin_assistant_revoke()}
						</Button>
					</div>
				{/each}
			{/if}
		</Card.Content>
	</Card.Root>
{/snippet}
{#snippet limits()}
	<Card.Root>
		<Card.Header>
			<Card.Title>
				{m.admin_assistant_limits()}
			</Card.Title>
			<Card.Description>
				{m.admin_assistant_usage({ used: config.usedToday, total: config.deploymentLimit })}
			</Card.Description>
		</Card.Header>
		<Card.Content>
			<form
				class="space-y-4"
				onsubmit={(e) => {
					e.preventDefault();
					void submit({ userLimit, deploymentLimit });
				}}
			>
				<div class="grid gap-3 @min-[54rem]:grid-cols-2">
					<div class="space-y-2">
						<Label for="assistant-user-limit">{m.admin_assistant_userLimit()}</Label>
						<Input
							class="h-11"
							type="number"
							min={1}
							max={deploymentLimit}
							required
							id="assistant-user-limit"
							bind:value={userLimit}
						/>
					</div>
					<div class="space-y-2">
						<Label for="assistant-total-limit">{m.admin_assistant_deploymentLimit()}</Label>
						<Input
							class="h-11"
							type="number"
							min={1}
							max={1000000}
							required
							id="assistant-total-limit"
							bind:value={deploymentLimit}
						/>
					</div>
				</div>
				<Button
					class="h-11"
					type="submit"
					variant="secondary"
					disabled={busy ||
						(userLimit === config.userLimit && deploymentLimit === config.deploymentLimit)}
				>
					{m.admin_assistant_saveLimits()}
				</Button>
			</form>
			{#if config.workspaceKeysAllowed}
				<p class="mt-5 border-t pt-5 text-sm text-muted-foreground">
					{m.admin_assistant_workspacePolicy()}
				</p>
			{/if}
			<div class="mt-5 flex items-start justify-between gap-4 border-t pt-5">
				<div class="min-w-0 space-y-1.5">
					<Label for="assistant-personal-keys" class="leading-snug">
						{m.admin_assistant_personalToggle()}
					</Label>
					<p
						id="assistant-personal-hint"
						class="text-sm [overflow-wrap:anywhere] text-muted-foreground"
					>
						{policyLocked
							? m.admin_assistant_personalLocked()
							: pendingEdits
								? m.admin_assistant_personalPending()
								: m.admin_assistant_personalHint()}
					</p>
				</div>
				<Switch
					id="assistant-personal-keys"
					class="relative mt-1 shrink-0 after:absolute after:-inset-3 after:content-['']"
					aria-describedby="assistant-personal-hint"
					disabled={busy || policyLocked || pendingEdits}
					bind:checked={
						() => !!config.personalKeysEnabled,
						(personalKeysEnabled) => {
							void submit({ personalKeysEnabled });
						}
					}
				/>
			</div>
		</Card.Content>
	</Card.Root>
{/snippet}
