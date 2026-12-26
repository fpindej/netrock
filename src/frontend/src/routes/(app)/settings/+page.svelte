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

<div class="@container space-y-6">
	<PageHeader title={m.settings_title()} description={m.settings_description()} />
	<!-- Size against the space left by the sidebar. On wide screens activity has its own column. -->
	<div
		class="grid items-start gap-5 @min-[54rem]:grid-cols-[minmax(0,1.15fr)_minmax(0,1fr)] @min-[54rem]:grid-rows-[auto_1fr] @min-[104rem]:grid-cols-[minmax(0,1.2fr)_minmax(0,1fr)_minmax(0,0.9fr)] @min-[104rem]:grid-rows-1"
	>
		<AppearanceCard />
		<div class="min-w-0 space-y-5 @min-[54rem]:row-span-2 @min-[104rem]:row-span-1">
			{#if hasPassword}
				<ChangePasswordForm />
			{:else}
				<SetPasswordForm onPasswordSet={() => (hasPassword = true)} />
			{/if}
			<div id="security" class="scroll-mt-6">
				<TwoFactorCard bind:twoFactorEnabled {hasPassword} />
			</div>
			<ConnectedAccountsCard bind:linkedProviders {hasPassword} />
		</div>
		<div id="activity" class="min-w-0 scroll-mt-6"><ActivityLog /></div>
	</div>
	<section class="flex flex-col gap-4 border-t pt-6 sm:flex-row sm:items-center sm:gap-8">
		<div class="space-y-1">
			<h2 class="font-semibold">{m.settings_deleteAccount_title()}</h2>
			<p class="max-w-prose text-sm text-muted-foreground">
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
			class="min-h-11 w-full text-destructive hover:text-destructive sm:w-auto"
			disabled={!hasPassword}
			aria-describedby={hasPassword ? undefined : deletePasswordHintId}
			onclick={() => (deleteDialogOpen = true)}
		>
			{m.settings_deleteAccount_title()}
		</Button>
	</section>
</div>

<DeleteAccountDialog bind:open={deleteDialogOpen} />
