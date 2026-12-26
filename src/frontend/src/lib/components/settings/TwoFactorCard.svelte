<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';
	import { Badge } from '#lib/components/ui/badge';
	import { ShieldCheck, ShieldOff } from '@lucide/svelte';
	import PasswordRequiredHint from './PasswordRequiredHint.svelte';
	import TwoFactorSetupDialog from './TwoFactorSetupDialog.svelte';
	import TwoFactorDisableDialog from './TwoFactorDisableDialog.svelte';
	import TwoFactorRecoveryCodesDialog from './TwoFactorRecoveryCodesDialog.svelte';

	interface Props {
		twoFactorEnabled: boolean;
		hasPassword: boolean;
	}

	let { twoFactorEnabled = $bindable(), hasPassword }: Props = $props();

	const passwordHintId = 'twoFactorPasswordRequired';
	let passwordHintRef = $derived(hasPassword ? undefined : passwordHintId);

	let setupDialogOpen = $state(false);
	let disableDialogOpen = $state(false);
	let regenerateDialogOpen = $state(false);
</script>

<Card.Root class="@container">
	<Card.Header>
		<div class="flex flex-col items-start justify-between gap-3 @md:flex-row">
			<div class="min-w-0 space-y-1 wrap-anywhere">
				<Card.Title>{m.settings_twoFactor_title()}</Card.Title>
				<Card.Description>{m.settings_twoFactor_description()}</Card.Description>
			</div>
			{#if twoFactorEnabled}
				<Badge variant="default" class="shrink-0">
					<ShieldCheck class="me-1 h-3 w-3" />
					{m.settings_twoFactor_enabled()}
				</Badge>
			{:else}
				<Badge variant="secondary" class="shrink-0">
					<ShieldOff class="me-1 h-3 w-3" />
					{m.settings_twoFactor_disabled()}
				</Badge>
			{/if}
		</div>
	</Card.Header>
	<Card.Content class="space-y-3">
		<div
			class="flex flex-col gap-4 @md:flex-row @md:flex-wrap @md:items-center @md:justify-between"
		>
			<p class="text-sm text-muted-foreground">
				{twoFactorEnabled
					? m.settings_twoFactor_statusEnabled()
					: m.settings_twoFactor_statusDisabled()}
			</p>
			<div class="flex flex-col gap-2 @md:flex-row @md:flex-wrap @md:justify-end">
				{#if twoFactorEnabled}
					<Button
						variant="outline"
						class="h-auto min-h-11 w-full max-w-full whitespace-normal @md:w-auto"
						disabled={!hasPassword}
						aria-describedby={passwordHintRef}
						onclick={() => (regenerateDialogOpen = true)}
					>
						{m.settings_twoFactor_regenerateCodes()}
					</Button>
					<Button
						variant="destructive"
						class="h-auto min-h-11 w-full max-w-full whitespace-normal @md:w-auto"
						disabled={!hasPassword}
						aria-describedby={passwordHintRef}
						onclick={() => (disableDialogOpen = true)}
					>
						{m.settings_twoFactor_disable()}
					</Button>
				{:else}
					<Button
						variant="outline"
						class="h-auto min-h-11 w-full max-w-full whitespace-normal @md:w-auto"
						onclick={() => (setupDialogOpen = true)}
					>
						{m.settings_twoFactor_enable()}
					</Button>
				{/if}
			</div>
		</div>
		{#if twoFactorEnabled && !hasPassword}
			<PasswordRequiredHint
				id={passwordHintId}
				message={m.settings_twoFactor_passwordRequiredHint()}
			/>
		{/if}
	</Card.Content>
</Card.Root>

<TwoFactorSetupDialog bind:open={setupDialogOpen} onEnabled={() => (twoFactorEnabled = true)} />
<TwoFactorDisableDialog
	bind:open={disableDialogOpen}
	onDisabled={() => (twoFactorEnabled = false)}
/>
<TwoFactorRecoveryCodesDialog bind:open={regenerateDialogOpen} />
