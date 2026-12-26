<script lang="ts">
	import { refreshAll } from '$app/navigation';
	import { PageHeader, WorkspaceGrid } from '#lib/components/common';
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
	import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
	import { AssistantTrigger, AssistantPersonalKeys } from '#lib/components/assistant';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	const deletePasswordHintId = 'deleteAccountPasswordRequired';

	let twoFactorEnabled = $derived(data.user.twoFactorEnabled);
	let hasPassword = $derived(data.user.hasPassword);
	let linkedProviders = $derived(data.user.linkedProviders);
	let deleteDialogOpen = $state(false);
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_settings_title() })}</title>
	<meta name="description" content={m.meta_settings_description()} />
</svelte:head>

<WorkspaceGrid>
	{#snippet header()}
		<PageHeader title={m.settings_title()} description={m.settings_description()}>
			{#snippet actions()}<AssistantTrigger />{/snippet}
		</PageHeader>
	{/snippet}
	{#snippet primary()}<AppearanceCard />{/snippet}
	{#snippet secondary()}
		{#if hasPassword}
			<ChangePasswordForm />
		{:else}
			<SetPasswordForm
				onPasswordSet={() => {
					hasPassword = true;
					void refreshAll();
				}}
			/>
		{/if}
		<div id="security" class="scroll-mt-6">
			<TwoFactorCard
				bind:twoFactorEnabled={
					() => twoFactorEnabled,
					(value) => {
						twoFactorEnabled = value;
						void refreshAll();
					}
				}
				{hasPassword}
			/>
		</div>
		{#if hasPermission(data.user, Permissions.Assistant.Use)}
			{#key data.user.id}<AssistantPersonalKeys
					providers={hasPermission(data.user, Permissions.Assistant.PersonalKeys)
						? Object.keys(data.assistantStatus?.personalModels ?? {})
						: []}
				/>{/key}
		{/if}
		<ConnectedAccountsCard
			bind:linkedProviders={
				() => linkedProviders,
				(value) => {
					linkedProviders = value;
					void refreshAll();
				}
			}
			{hasPassword}
		/>
	{/snippet}
	{#snippet belowPrimary()}<div id="activity" class="scroll-mt-6"><ActivityLog /></div>{/snippet}
	{#snippet belowSecondary()}
		<section
			class="flex flex-col gap-4 rounded-xl border bg-card p-5 shadow-card sm:p-6 @min-[68rem]:flex-row @min-[68rem]:items-center @min-[68rem]:justify-between"
		>
			<div class="space-y-1">
				<h2 class="font-semibold">{m.settings_deleteAccount_title()}</h2>
				<p class="text-sm text-muted-foreground">
					{m.settings_deleteAccount_dangerDescription()}
				</p>
				{#if !hasPassword}
					<PasswordRequiredHint
						id={deletePasswordHintId}
						message={m.settings_deleteAccount_passwordRequiredHint()}
					/>
				{/if}
			</div>
			<Button
				variant="outline"
				class="h-auto min-h-11 w-full whitespace-normal text-destructive hover:text-destructive @min-[68rem]:w-auto"
				disabled={!hasPassword}
				aria-describedby={hasPassword ? undefined : deletePasswordHintId}
				onclick={() => (deleteDialogOpen = true)}
			>
				{m.settings_deleteAccount_title()}
			</Button>
		</section>
	{/snippet}
</WorkspaceGrid>

<DeleteAccountDialog bind:open={deleteDialogOpen} />
