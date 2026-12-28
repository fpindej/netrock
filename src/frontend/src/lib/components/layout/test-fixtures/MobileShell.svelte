<script lang="ts">
	import { page } from '$app/state';
	import { AssistantHost, AssistantTrigger } from '#lib/components/assistant';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import type { User, AssistantStatus } from '#lib/types';
	import { MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';
	import AppSidebar from '../AppSidebar.svelte';
	import Header from '../Header.svelte';
	import ShortcutsHelp from '../ShortcutsHelp.svelte';

	interface Props {
		user: User;
		status?: AssistantStatus;
	}

	let { user, status }: Props = $props();
	let workspace = $derived(
		page.params.tenantId && status?.membershipId
			? {
					tenantId: page.params.tenantId,
					membershipId: status.membershipId,
					name: 'North Studio',
					canManageMembers: false,
					isOwner: false,
					permissions: ['assistant.use']
				}
			: undefined
	);
</script>

<!-- Test fixture: the (app) shell pieces the mobile drawer interacts with. -->
<AssistantHost {user} {status} available={!!status?.isAvailable} tenantId={page.params.tenantId}>
	{#snippet shell(panel)}
		<Sidebar.Provider class="h-dvh overflow-hidden">
			<AppSidebar
				{user}
				{workspace}
				workspaceLabel={workspace?.name}
				destinations={workspace ? [workspace] : []}
			/>
			<Sidebar.Inset>
				<Header {user} />
				<div id={MAIN_CONTENT_ID} tabindex="-1" class="flex min-h-0 flex-1 flex-col">
					{@render panel()}
					{#if page.route.id !== '/(app)/t/[tenantId]/assistant'}
						<h1>Current page</h1>
						{#if page.params.tenantId}<AssistantTrigger />{/if}
					{/if}
				</div>
			</Sidebar.Inset>
		</Sidebar.Provider>
		<ShortcutsHelp />
	{/snippet}
</AssistantHost>
