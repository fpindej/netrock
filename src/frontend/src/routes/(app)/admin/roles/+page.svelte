<script lang="ts">
	import { PageHeader } from '#lib/components/common/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as Alert from '#lib/components/ui/alert/index.ts';
	import {
		CreateRoleDialog,
		RankRulesPanel,
		RoleAuthorityBanner,
		RoleLadder,
		RolePlacementDialog
	} from '#lib/components/admin/index.ts';
	import { createCooldown } from '#lib/state/index.ts';
	import {
		canMoveRole,
		hasPermission,
		Permissions,
		ROLE_DRAG_POINTER_QUERY
	} from '#lib/utils/index.ts';
	import { MediaQuery } from 'svelte/reactivity';
	import { Plus, TriangleAlert } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import type { AdminRole } from '#lib/types/index.ts';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let createDialogOpen = $state(false);
	let moveDialogOpen = $state(false);
	let movingRole = $state<AdminRole | null>(null);

	function openMoveDialog(role: AdminRole) {
		movingRole = role;
		moveDialogOpen = true;
	}

	// The server's canManageRoles when the caller authority loaded, else the session permission.
	let canManageRoles = $derived(
		data.authority?.canManageRoles ?? hasPermission(data.user, Permissions.Roles.Manage)
	);

	// One rate-limit cooldown for both ways of moving a role: the Move dialog and drag and drop.
	const moveCooldown = createCooldown();
	// The ladder offers drag and drop on a mouse, on the roles with Move; the banner says so.
	const mouse = new MediaQuery(ROLE_DRAG_POINTER_QUERY, false);
	let offersDrag = $derived(canManageRoles && mouse.current && data.roles.some(canMoveRole));
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminRoles_title() })}</title>
	<meta name="description" content={m.meta_adminRoles_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.admin_roles_title()} description={m.admin_roles_description()}>
		{#snippet actions()}
			{#if canManageRoles}
				<Button
					class="min-h-11 w-full shrink-0 sm:w-auto"
					onclick={() => (createDialogOpen = true)}
				>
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
		<RoleAuthorityBanner authority={data.authority} roles={data.roles} {offersDrag} />
	{/if}

	<div class="grid gap-6 xl:grid-cols-[minmax(0,1fr)_20rem] xl:items-start">
		<RoleLadder
			roles={data.roles}
			authority={data.authority}
			onMove={canManageRoles ? openMoveDialog : undefined}
			cooldown={moveCooldown}
		/>
		<RankRulesPanel class="xl:sticky xl:top-6" />
	</div>
</div>

{#if canManageRoles}
	<CreateRoleDialog bind:open={createDialogOpen} />
	<RolePlacementDialog
		bind:open={moveDialogOpen}
		role={movingRole}
		roles={data.roles}
		cooldown={moveCooldown}
	/>
{/if}
