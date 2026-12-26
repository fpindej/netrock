<script lang="ts">
	import * as Alert from '#lib/components/ui/alert';
	import * as Card from '#lib/components/ui/card';
	import { Label } from '#lib/components/ui/label';
	import { Switch } from '#lib/components/ui/switch';
	import { toast } from '#lib/components/ui/sonner';
	import { browserClient, getErrorMessage, handleMutationError, isRateLimited } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import { refreshAll } from '$app/navigation';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import { CircleAlert } from '@lucide/svelte';
	import type { AssistantSettings } from '#lib/types';
	import { describeAvailability, isBlockedByEnvironment } from './assistant-availability';

	interface Props {
		settings: AssistantSettings;
	}

	let { settings }: Props = $props();

	let saving = $state(false);
	let refusal = $state<string | null>(null);
	// The state being requested, shown until the reload brings the stored one back.
	let requested = $state<boolean | null>(null);
	const cooldown = createCooldown();

	let checked = $derived(requested ?? settings.isEnabled);

	let blocked = $derived(isBlockedByEnvironment(settings.availability));
	// Turning on is refused while the environment blocks it; turning off always works.
	let disabled = $derived(saving || cooldown.active || (blocked && !settings.isEnabled));
	const statusId = 'assistant-switch-status';

	async function setEnabled(isEnabled: boolean) {
		if (saving) return;
		saving = true;
		requested = isEnabled;
		refusal = null;
		try {
			const { response, error } = await browserClient.PUT('/api/v1/admin/assistant', {
				body: { isEnabled }
			});
			if (response.ok) {
				toast.success(isEnabled ? m.admin_assistant_turnedOn() : m.admin_assistant_turnedOff());
			} else if (isRateLimited(response)) {
				handleMutationError(response, error, { cooldown, fallback: m.admin_assistant_saveError() });
			} else {
				refusal = getErrorMessage(error, m.admin_assistant_saveError());
			}
		} catch {
			refusal = m.admin_assistant_saveError();
		} finally {
			await refreshAll();
			requested = null;
			saving = false;
		}
	}
</script>

<Card.Root>
	<Card.Header>
		<div class="flex items-start justify-between gap-4">
			<div class="min-w-0 space-y-1.5">
				<Card.Title>
					<Label for="assistant-switch" class="text-base leading-none font-semibold">
						{m.admin_assistant_switchLabel()}
					</Label>
				</Card.Title>
				<Card.Description>{m.admin_assistant_switchDescription()}</Card.Description>
			</div>
			<Switch
				id="assistant-switch"
				bind:checked={() => checked, setEnabled}
				{disabled}
				aria-describedby={statusId}
				class="relative mt-1 after:absolute after:-inset-3 after:content-['']"
			/>
		</div>
	</Card.Header>
	<Card.Content class="space-y-4">
		<p id={statusId} class="text-sm font-medium" aria-live="polite">
			{describeAvailability(settings.availability)}
		</p>

		{#if blocked && settings.isEnabled}
			<p class="text-sm text-muted-foreground">{m.admin_assistant_switchStoredOn()}</p>
		{/if}

		<p class="text-sm text-muted-foreground">{m.admin_assistant_dataSent()}</p>
		{#if refusal}
			<Alert.Root variant="destructive">
				<CircleAlert class="h-4 w-4" aria-hidden="true" />
				<Alert.Description>{refusal}</Alert.Description>
			</Alert.Root>
		{/if}

		{#if settings.model || settings.updatedAt}
			<div class="space-y-1 text-sm text-muted-foreground">
				{#if settings.model}
					<p class="[overflow-wrap:anywhere]">
						{m.admin_assistant_model({
							model: settings.configuration
								? `${settings.configuration.provider} / ${settings.model}`
								: settings.model
						})}
					</p>
				{/if}
				{#if settings.updatedAt}
					<p>
						{m.admin_assistant_lastChanged({
							date: new Date(settings.updatedAt).toLocaleString(getLocale())
						})}
					</p>
				{/if}
			</div>
		{/if}
	</Card.Content>
</Card.Root>
