<script lang="ts">
	import { PageHeader } from '$lib/components/common';
	import { Button } from '$lib/components/ui/button';
	import * as Alert from '$lib/components/ui/alert';
	import {
		CreateRoleDialog,
		RankRulesPanel,
		RoleAuthorityBanner,
		RoleLadder
	} from '$lib/components/admin';
	import { hasPermission, Permissions } from '$lib/utils';
	import { Plus, TriangleAlert } from '@lucide/svelte';
	import * as m from '$lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let createDialogOpen = $state(false);
	// The server's canManageRoles when the caller authority loaded, else the session permission.
	let canManageRoles = $derived(
		data.authority?.canManageRoles ?? hasPermission(data.user, Permissions.Roles.Manage)
	);
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminRoles_title() })}</title>
	<meta name="description" content={m.meta_adminRoles_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.admin_roles_title()} description={m.admin_roles_description()}>
		{#snippet actions()}
			{#if canManageRoles}
				<Button class="w-full shrink-0 sm:w-auto" onclick={() => (createDialogOpen = true)}>
					<Plus class="me-1 h-4 w-4" />
					{m.admin_roles_createRole()}
				</Button>
			{/if}
		{/snippet}
	</PageHeader>

	{#if data.authorityLoadFailed}
		<Alert.Root role="status">
			<TriangleAlert class="h-4 w-4" />
			<Alert.Description>{m.admin_roles_authorityUnavailable()}</Alert.Description>
		</Alert.Root>
	{/if}

	{#if data.authority}
		<RoleAuthorityBanner authority={data.authority} roles={data.roles} />
	{/if}

	<div class="grid gap-6 xl:grid-cols-[minmax(0,1fr)_20rem] xl:items-start">
		<RoleLadder roles={data.roles} authority={data.authority} />
		<RankRulesPanel
			roles={data.roles}
			tenantRankCeiling={data.authority?.tenantRankCeiling}
			class="xl:sticky xl:top-6"
		/>
	</div>
</div>

{#if canManageRoles}
	<CreateRoleDialog bind:open={createDialogOpen} roles={data.roles} authority={data.authority} />
{/if}
