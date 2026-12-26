<script lang="ts">
	import { PageHeader } from '#lib/components/common';
	import {
		AppearanceCard,
		ChangePasswordForm,
		PasswordRequiredHint,
		SetPasswordForm,
		DeleteAccountDialog,
		ActivityLog,
		TwoFactorCard
	} from '#lib/components/settings';
	import { ConnectedAccountsCard } from '#lib/components/oauth';
	import { AssistantHelpCard } from '#lib/components/assistant';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	const deletePasswordHintId = 'deleteAccountPasswordRequired';

	let twoFactorEnabled = $state(data.user.twoFactorEnabled);
	let hasPassword = $state(data.user.hasPassword);
	let linkedProviders = $state(data.user.linkedProviders);
	let deleteDialogOpen = $state(false);
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_settings_title() })}</title>
	<meta name="description" content={m.meta_settings_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.settings_title()} description={m.settings_description()} />
	<div class="space-y-8">
		<AppearanceCard />

		{#if hasPassword}
			<ChangePasswordForm />
		{:else}
			<SetPasswordForm onPasswordSet={() => (hasPassword = true)} />
		{/if}

		<TwoFactorCard bind:twoFactorEnabled {hasPassword} />

		<ConnectedAccountsCard bind:linkedProviders {hasPassword} />

		<ActivityLog />

		{#if data.assistantAvailable}
			<AssistantHelpCard routeLabel={m.nav_settings()} />
		{/if}

		<div class="space-y-4">
			<h4 class="text-sm font-medium text-destructive">{m.common_dangerZone()}</h4>
			<Card.Root class="border-destructive/50">
				<Card.Header>
					<Card.Title class="text-destructive">{m.settings_deleteAccount_title()}</Card.Title>
					<Card.Description>
						{m.settings_deleteAccount_dangerDescription()}
					</Card.Description>
				</Card.Header>
				<Card.Content class="space-y-3">
					<div class="flex flex-col gap-4 sm:flex-row sm:items-center sm:justify-between">
						<div>
							<p class="text-sm font-medium">{m.settings_deleteAccount_title()}</p>
							<p class="text-sm text-muted-foreground">
								{m.settings_deleteAccount_description()}
							</p>
						</div>
						<Button
							variant="destructive"
							class="w-full sm:w-auto"
							disabled={!hasPassword}
							aria-describedby={hasPassword ? undefined : deletePasswordHintId}
							onclick={() => (deleteDialogOpen = true)}
						>
							{m.settings_deleteAccount_title()}
						</Button>
					</div>
					{#if !hasPassword}
						<PasswordRequiredHint
							id={deletePasswordHintId}
							message={m.settings_deleteAccount_passwordRequiredHint()}
						/>
					{/if}
				</Card.Content>
			</Card.Root>
		</div>
	</div>
</div>

<DeleteAccountDialog bind:open={deleteDialogOpen} />
