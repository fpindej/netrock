<script lang="ts">
	import { PageHeader } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import * as Alert from '#lib/components/ui/alert';
	import {
		CreateRoleDialog,
		RankRulesPanel,
		RoleAuthorityBanner,
		RoleLadder,
		RolePlacementDialog
	} from '#lib/components/admin';
	import { createCooldown } from '#lib/state';
	import { canMoveRole, hasPermission, Permissions, ROLE_DRAG_POINTER_QUERY } from '#lib/utils';
	import { MediaQuery } from 'svelte/reactivity';
	import { Plus, TriangleAlert } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { AdminRole } from '#lib/types';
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

<div class="workspace-canvas">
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

	<div
		class="grid items-start gap-4 sm:gap-5 @min-[64rem]:grid-cols-[minmax(0,1fr)_22rem] @min-[64rem]:grid-rows-[auto_1fr]"
	>
		{#if data.authority}
			<div class="@min-[64rem]:col-start-2 @min-[64rem]:row-start-1">
				<RoleAuthorityBanner authority={data.authority} roles={data.roles} {offersDrag} />
			</div>
		{/if}
		<div class="min-w-0 @min-[64rem]:col-start-1 @min-[64rem]:row-span-2 @min-[64rem]:row-start-1">
			<RoleLadder
				roles={data.roles}
				authority={data.authority}
				onMove={canManageRoles ? openMoveDialog : undefined}
				cooldown={moveCooldown}
			/>
		</div>
		<RankRulesPanel class="@min-[64rem]:col-start-2" />
	</div>
</div>

{#if canManageRoles}
	<CreateRoleDialog bind:open={createDialogOpen} userId={data.user.id} />
	<RolePlacementDialog
		bind:open={moveDialogOpen}
		role={movingRole}
		roles={data.roles}
		cooldown={moveCooldown}
	/>
{/if}
