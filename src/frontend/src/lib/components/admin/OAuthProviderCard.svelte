<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { Input } from '#lib/components/ui/input/index.ts';
	import { Label } from '#lib/components/ui/label/index.ts';
	import { FieldError } from '#lib/components/common/index.ts';
	import { Switch } from '#lib/components/ui/switch/index.ts';
	import { ProviderIcon } from '#lib/components/oauth/index.ts';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import { createCooldown, createFieldShakes } from '#lib/state/index.ts';
	import { Loader2 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import type { OAuthProviderConfig } from '#lib/types/index.ts';

	interface Props {
		provider: OAuthProviderConfig;
		canManage: boolean;
	}

	let { provider, canManage }: Props = $props();

	let isEnabled = $state(provider.isEnabled);
	let clientId = $state(provider.clientId ?? '');
	let clientSecret = $state('');
	let isSaving = $state(false);
	let isTesting = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const cooldown = createCooldown();
	const fieldShakes = createFieldShakes();

	let isDirty = $derived(
		isEnabled !== provider.isEnabled ||
			clientId !== (provider.clientId ?? '') ||
			clientSecret !== ''
	);

	async function save() {
		isSaving = true;
		fieldErrors = {};
		const { response, error } = await browserClient.PUT(
			'/api/v1/admin/oauth-providers/{provider}',
			{
				params: { path: { provider: provider.provider } },
				body: {
					isEnabled,
					clientId,
					clientSecret: clientSecret || undefined
				}
			}
		);
		isSaving = false;

		if (response.ok) {
			clientSecret = '';
			toast.success(m.admin_oauthProviders_saveSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_oauthProviders_saveError(),
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			});
		}
	}

	let hasCredentials = $derived(!!(clientId || provider.clientId));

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

<Card.Root>
	<Card.Header>
		<div class="flex items-center justify-between">
			<div class="flex min-w-0 items-center gap-2">
				<ProviderIcon provider={provider.provider} class="h-5 w-5 shrink-0" />
				<Card.Title class="truncate">{provider.displayName}</Card.Title>
			</div>
			<Switch
				checked={isEnabled}
				onCheckedChange={(v) => (isEnabled = v)}
				disabled={!canManage}
				aria-label={m.admin_oauthProviders_toggleEnabled()}
			/>
		</div>
		<Card.Description>
			{isEnabled
				? m.admin_oauthProviders_providerEnabled()
				: m.admin_oauthProviders_providerDisabled()}
		</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-4">
		<div class="space-y-2">
			<Label for="{provider.provider}-client-id">{m.admin_oauthProviders_clientId()}</Label>
			<Input
				id="{provider.provider}-client-id"
				bind:value={clientId}
				placeholder={m.admin_oauthProviders_clientIdPlaceholder()}
				disabled={!canManage}
				class={fieldShakes.class('clientId')}
				aria-invalid={!!fieldErrors.clientId}
				aria-describedby={fieldErrors.clientId ? `${provider.provider}-client-id-error` : undefined}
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
				disabled={!canManage}
				class={fieldShakes.class('clientSecret')}
				aria-invalid={!!fieldErrors.clientSecret}
				aria-describedby={fieldErrors.clientSecret
					? `${provider.provider}-client-secret-error`
					: undefined}
			/>
			<FieldError id="{provider.provider}-client-secret-error" message={fieldErrors.clientSecret} />
		</div>
	</Card.Content>
	{#if canManage}
		<Card.Footer class="flex flex-col gap-2 sm:flex-row sm:justify-end">
			<Button
				variant="outline"
				disabled={!hasCredentials || isTesting || cooldown.active}
				onclick={testConnection}
				class="w-full sm:w-auto"
			>
				{#if isTesting}
					<Loader2 class="me-2 h-4 w-4 animate-spin" />
				{/if}
				{m.admin_oauthProviders_testConnection()}
			</Button>
			<Button
				disabled={!isDirty || isSaving || cooldown.active}
				onclick={save}
				class="w-full sm:w-auto"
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
</Card.Root>
