<script lang="ts">
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { FieldError } from '#lib/components/common';
	import { Switch } from '#lib/components/ui/switch';
	import { ProviderIcon } from '#lib/components/oauth';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { createCooldown, createFieldShakes } from '#lib/state';
	import { Badge } from '#lib/components/ui/badge';
	import { ChevronDown, Loader2 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { OAuthProviderConfig } from '#lib/types';
	import { runAdminAction } from './admin-action';
	import { loadDependentUserCount } from './oauth-provider';

	interface Props {
		provider: OAuthProviderConfig;
		canManage: boolean;
	}

	let { provider, canManage }: Props = $props();

	const snapshot = () => ({
		isEnabled: provider.isEnabled,
		clientId: provider.clientId ?? '',
		version: provider.version
	});

	// The configuration the form was filled from. Another card's save also reloads `provider`, and
	// sending its new version with the older form values would defeat the conflict check.
	const initial = snapshot();
	let loaded = $state.raw(initial);
	let isEnabled = $state(initial.isEnabled);
	let clientId = $state(initial.clientId);
	let clientSecret = $state('');
	let isSaving = $state(false);
	let isTesting = $state(false);
	let disableDialogOpen = $state(false);
	let dependentUserCount = $state(0);
	let enabledSwitch = $state<HTMLElement | null>(null);
	let fieldErrors = $state<Record<string, string>>({});
	const cooldown = createCooldown();
	const fieldShakes = createFieldShakes();

	let isDirty = $derived(
		isEnabled !== loaded.isEnabled || clientId !== loaded.clientId || clientSecret !== ''
	);

	$effect(() => {
		if (!isDirty && !isSaving && provider.version !== loaded.version) resetForm();
	});

	function resetForm() {
		loaded = snapshot();
		isEnabled = loaded.isEnabled;
		clientId = loaded.clientId;
		clientSecret = '';
	}

	async function save() {
		if (isSaving) return;
		isSaving = true;
		try {
			if (loaded.isEnabled && !isEnabled) {
				const count = await loadDependentUserCount(provider.provider, cooldown);
				if (count === null) return;
				if (count > 0) {
					dependentUserCount = count;
					disableDialogOpen = true;
					return;
				}
			}
			await submit();
		} finally {
			isSaving = false;
		}
	}

	async function confirmDisable() {
		if (isSaving) return;
		isSaving = true;
		try {
			await submit();
		} finally {
			isSaving = false;
			// Also closes after a failure: the next save counts again, and field errors are in the card.
			disableDialogOpen = false;
		}
	}

	function setDisableDialogOpen(open: boolean) {
		if (isSaving) return;
		disableDialogOpen = open;
		if (!open) isEnabled = loaded.isEnabled;
	}

	async function submit() {
		fieldErrors = {};
		const outcome = { hasConflict: false };
		const succeeded = await runAdminAction(
			async () => {
				const result = await browserClient.PUT('/api/v1/admin/oauth-providers/{provider}', {
					params: { path: { provider: provider.provider } },
					body: {
						isEnabled,
						clientId,
						clientSecret: clientSecret || undefined,
						expectedVersion: loaded.version
					}
				});
				outcome.hasConflict =
					getErrorCode(result.error) === 'external_auth_provider_config_conflict';
				return result;
			},
			{
				cooldown,
				fallback: m.admin_oauthProviders_saveError(),
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			}
		);
		if (!succeeded && !outcome.hasConflict) return;

		if (succeeded) toast.success(m.admin_oauthProviders_saveSuccess());
		clientSecret = '';
		await refreshAll();
		resetForm();
	}

	let hasCredentials = $derived(!!provider.clientId && provider.hasClientSecret);

	async function testConnection() {
		isTesting = true;
		const { response, error } = await browserClient.POST(
			'/api/v1/admin/oauth-providers/{provider}/test',
			{
				params: { path: { provider: provider.provider } }
			}
		);
		isTesting = false;

		if (response.ok) {
			toast.success(m.admin_oauthProviders_testConnectionSuccess());
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_oauthProviders_testConnectionError()
			});
		}
	}
</script>

<Card.Root class="rounded-none border-0 bg-transparent shadow-none not-last:border-b">
	<details class="group">
		<summary
			class="flex cursor-pointer list-none items-center gap-3 rounded-xl p-4 hover:bg-muted/50 sm:px-6 [&::-webkit-details-marker]:hidden"
		>
			<span class="grid size-10 shrink-0 place-items-center rounded-xl border bg-background">
				<ProviderIcon provider={provider.provider} class="size-5" />
			</span>
			<span class="min-w-0 flex-1 text-sm font-semibold wrap-anywhere">
				{provider.displayName}
				{#if isDirty}<span class="block text-xs font-normal text-muted-foreground">
						{m.admin_oauthProviders_unsaved()}
					</span>{/if}
			</span>
			<Badge variant={provider.isEnabled ? 'successSoft' : 'secondary'}>
				{provider.isEnabled
					? m.admin_oauthProviders_providerEnabled()
					: m.admin_oauthProviders_providerDisabled()}
			</Badge>
			<ChevronDown
				class="size-4 shrink-0 text-muted-foreground group-open:rotate-180"
				aria-hidden="true"
			/>
		</summary>
		<Card.Content class="space-y-4 px-4 sm:px-6">
			<div class="flex items-center justify-between gap-2 border-t pt-4">
				<Label for="{provider.provider}-enabled">{m.admin_oauthProviders_toggleEnabled()}</Label>
				<Switch
					bind:ref={enabledSwitch}
					checked={isEnabled}
					onCheckedChange={(v) => (isEnabled = v)}
					disabled={!canManage || isSaving}
					id="{provider.provider}-enabled"
				/>
			</div>
			<div class="grid gap-4 @min-[54rem]:grid-cols-2">
				<div class="space-y-2">
					<Label for="{provider.provider}-client-id">{m.admin_oauthProviders_clientId()}</Label>
					<Input
						id="{provider.provider}-client-id"
						bind:value={clientId}
						placeholder={m.admin_oauthProviders_clientIdPlaceholder()}
						disabled={!canManage || isSaving}
						class={fieldShakes.class('clientId')}
						aria-invalid={!!fieldErrors.clientId}
						aria-describedby={fieldErrors.clientId
							? `${provider.provider}-client-id-error`
							: undefined}
					/>
					<FieldError id="{provider.provider}-client-id-error" message={fieldErrors.clientId} />
				</div>
				<div class="space-y-2">
					<Label for="{provider.provider}-client-secret">
						{m.admin_oauthProviders_clientSecret()}
					</Label>
					<Input
						id="{provider.provider}-client-secret"
						type="password"
						bind:value={clientSecret}
						placeholder={provider.hasClientSecret
							? m.admin_oauthProviders_secretUnchanged()
							: m.admin_oauthProviders_clientSecretPlaceholder()}
						disabled={!canManage || isSaving}
						class={fieldShakes.class('clientSecret')}
						aria-invalid={!!fieldErrors.clientSecret}
						aria-describedby={fieldErrors.clientSecret
							? `${provider.provider}-client-secret-error`
							: undefined}
					/>
					<FieldError
						id="{provider.provider}-client-secret-error"
						message={fieldErrors.clientSecret}
					/>
				</div>
			</div>
		</Card.Content>
		{#if canManage}
			<Card.Footer
				class="flex flex-col gap-2 px-4 sm:px-6 @min-[42rem]:flex-row @min-[42rem]:justify-end"
			>
				{#if !hasCredentials || isDirty}<p class="me-auto text-xs text-muted-foreground">
						{m.admin_oauthProviders_testHint()}
					</p>{/if}
				<Button
					variant="outline"
					disabled={!hasCredentials || isDirty || isSaving || isTesting || cooldown.active}
					onclick={testConnection}
					class="w-full @min-[42rem]:w-auto"
				>
					{#if isTesting}
						<Loader2 class="me-2 h-4 w-4 animate-spin" />
					{/if}
					{m.admin_oauthProviders_testConnection()}
				</Button>
				<Button
					disabled={!isDirty || isTesting || isSaving || cooldown.active}
					onclick={save}
					class="w-full @min-[42rem]:w-auto"
				>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if isSaving}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{/if}
						{m.admin_oauthProviders_save()}
					{/if}
				</Button>
			</Card.Footer>
		{/if}
	</details>
</Card.Root>

<AlertDialog.Root bind:open={() => disableDialogOpen, setDisableDialogOpen}>
	<AlertDialog.Content
		onCloseAutoFocus={(event) => {
			event.preventDefault();
			enabledSwitch?.focus();
		}}
	>
		<AlertDialog.Header>
			<AlertDialog.Title>
				{m.admin_oauthProviders_disableTitle({ provider: provider.displayName })}
			</AlertDialog.Title>
			<AlertDialog.Description>
				{m.admin_oauthProviders_disableDescription({
					count: dependentUserCount,
					provider: provider.displayName
				})}
			</AlertDialog.Description>
		</AlertDialog.Header>
		<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
			<AlertDialog.Cancel class="min-h-11" disabled={isSaving}>
				{m.common_cancel()}
			</AlertDialog.Cancel>
			<AlertDialog.Action
				class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
				disabled={isSaving || cooldown.active}
				onclick={confirmDisable}
			>
				{#if cooldown.active}
					{m.common_waitSeconds({ seconds: cooldown.remaining })}
				{:else}
					{#if isSaving}
						<Loader2 class="me-2 h-4 w-4 animate-spin" />
					{/if}
					{m.admin_oauthProviders_disableConfirm()}
				{/if}
			</AlertDialog.Action>
		</AlertDialog.Footer>
	</AlertDialog.Content>
</AlertDialog.Root>
