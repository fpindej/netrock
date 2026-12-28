<script lang="ts">
	import { PageHeader, WorkspaceGrid } from '#lib/components/common';
	import { AppearanceCard, ChangePasswordForm } from '#lib/components/settings';
	import { page } from '$app/state';
	import { AssistantHost, AssistantTrigger } from '#lib/components/assistant';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import type { User, AssistantStatus, WorkspaceAccess, WorkspaceDestination } from '#lib/types';
	import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';
	import AppSidebar from '../AppSidebar.svelte';
	import Header from '../Header.svelte';
	import ShortcutsHelp from '../ShortcutsHelp.svelte';

	interface Props {
		user: User;
		status?: AssistantStatus;
		destinations?: WorkspaceDestination[];
		navigation?: WorkspaceAccess;
		excluded?: string;
		settingsForm?: boolean;
	}

	let {
		user,
		status,
		destinations = [{ tenantId: '00000000-0000-0000-0000-00000000000a', name: 'North Studio' }],
		navigation,
		settingsForm,
		excluded
	}: Props = $props();
	let workspace = $derived(
		page.params.tenantId && status?.membershipId
			? {
					tenantId: page.params.tenantId,
					membershipId: status.membershipId,
					name:
						destinations.find((item) => item.tenantId === page.params.tenantId)?.name ??
						'North Studio',
					canManageMembers: false,
					isOwner: false,
					permissions: ['assistant.use']
				}
			: undefined
	);
</script>

<!-- Test fixture: the (app) shell pieces the mobile drawer interacts with. -->
<AssistantHost
	workspaceLabel={workspace?.name}
	{destinations}
	{navigation}
	{excluded}
	{user}
	{status}
	available={!!status?.isAvailable}
	tenantId={page.params.tenantId}
>
	{#snippet shell(panel, resume)}
		<Sidebar.Provider class="h-dvh overflow-hidden">
			<AppSidebar
				{user}
				{workspace}
				workspaceLabel={workspace?.name}
				destinations={workspace ? [workspace] : []}
			/>
			<Sidebar.Inset>
				<Header {user} />
				<div
					id={MAIN_CONTENT_ID}
					tabindex="-1"
					class="flex min-h-0 flex-1 flex-col overflow-y-auto"
				>
					{@render panel()}
					{#if page.route.id !== '/(app)/t/[tenantId]/assistant'}
						{#if settingsForm && page.route.id === '/(app)/settings'}
							<div class="shrink-0 px-9 pt-9 pb-96">
								<WorkspaceGrid>
									{#snippet header()}<PageHeader title="Settings" />{/snippet}
									{#snippet primary()}<AppearanceCard />{/snippet}
									{#snippet secondary()}<ChangePasswordForm />{/snippet}
								</WorkspaceGrid>
							</div>
						{:else}
							<h1>Current page</h1>
						{/if}
						{#if page.params.tenantId}<AssistantTrigger />{/if}
					{/if}
				</div>
				{@render resume()}
			</Sidebar.Inset>
		</Sidebar.Provider>
		<ShortcutsHelp />
	{/snippet}
</AssistantHost>
