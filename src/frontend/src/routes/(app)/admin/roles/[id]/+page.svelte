<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import { untrack } from 'svelte';
	import { Badge } from '#lib/components/ui/badge';
	import { PageHeader } from '#lib/components/common';
	import {
		RoleDetailsCard,
		RolePermissionsSection,
		RoleDeleteSection,
		RolePositionCard
	} from '#lib/components/admin';
	import { CircleCheck, Eye, Lock } from '@lucide/svelte';
	import { createCooldown, createFormRecovery } from '#lib/state';
	import { setDynamicLabel, clearDynamicLabel } from '#lib/state/breadcrumb.svelte.ts';
	import {
		getGrantablePermissions,
		getRoleDetailStatus,
		getRoleEditorState,
		hasPermission,
		isPlatformScope,
		Permissions,
		ROLE_STATUS_BADGE_VARIANTS
	} from '#lib/utils';
	import type { RoleDetailsNotice, RolePermissionsNotice, RoleStatus } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	const detailsNoticeMessages: Record<RoleDetailsNotice, () => string> = {
		readOnly: m.common_readOnlyNotice,
		descriptionOnly: m.admin_roles_descriptionOnlyNotice,
		cannotManage: m.admin_roles_cannotManageNotice
	};
	const permissionsNoticeMessages: Record<RolePermissionsNotice, () => string> = {
		readOnly: m.common_readOnlyNotice,
		permissionsFixed: m.admin_roles_permissionsFixedNotice,
		permissionsRank: m.admin_roles_permissionsRankNotice,
		cannotManage: m.admin_roles_cannotManageNotice
	};

	let grantsAllPermissions = $derived(data.role.grantsAllPermissions);
	let isSystem = $derived(data.role.isSystem);
	let isPlatform = $derived(isPlatformScope(data.role.scope));
	let hasRolesManage = $derived(
		data.authority?.canManageRoles ?? hasPermission(data.user, Permissions.Roles.Manage)
	);
	let editor = $derived(
		getRoleEditorState({
			hasRolesManage,
			canManage: data.role.canManage,
			canEditDescription: data.role.canEditDescription,
			grantsAllPermissions,
			isSystem,
			userCount: data.role.userCount,
			positionChangeable: (data.role.rankRange ?? null) !== null
		})
	);
	let detailsNotice = $derived(
		editor.detailsNotice ? detailsNoticeMessages[editor.detailsNotice]() : undefined
	);
	let permissionsNotice = $derived(
		editor.permissionsNotice ? permissionsNoticeMessages[editor.permissionsNotice]() : undefined
	);

	// Only an editable permission list marks the permissions the caller does not hold.
	let grantable = $derived(
		getGrantablePermissions(editor.canEditPermissions, data.role.grantablePermissions)
	);

	/** The caller's standing on this role: the roles page pill and reason, from the server flags. */
	let status = $derived(getRoleDetailStatus(data.role, hasRolesManage));
	const statusIcons: Record<RoleStatus, typeof Lock> = {
		viewOnly: Eye,
		canManage: CircleCheck,
		locked: Lock
	};
	let StatusIcon = $derived(statusIcons[status.status]);

	const roleFields = () => ({
		name: data.role.name,
		description: data.role.description ?? ''
	});
	const details = createFormRecovery('role-edit', untrack(roleFields));
	$effect(() => {
		details.sync({ userId: data.user.id, resourceId: data.role.id }, roleFields(), [
			...(editor.canEditName ? [] : (['name'] as const)),
			...(editor.canEditDescription ? [] : (['description'] as const))
		]);
	});
	$effect(() => details.persist());

	let permissionsDirty = $state(false);

	const cooldown = createCooldown();

	$effect(() => {
		setDynamicLabel(data.role.name);
		return () => clearDynamicLabel();
	});
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: data.role.name })}</title>
</svelte:head>

<div class="workspace-canvas">
	<!-- The title and its badges sit together, as on user detail. -->
	<PageHeader title={data.role.name}>
		{#snippet meta()}
			<div class="flex flex-wrap items-center gap-x-3 gap-y-2 pt-1">
				{#if isSystem}
					<Badge variant="outline">{m.admin_roles_system()}</Badge>
				{/if}
				{#if isPlatform}
					<Badge variant="outline">{m.admin_roles_platform()}</Badge>
				{/if}
				<Badge variant={ROLE_STATUS_BADGE_VARIANTS[status.status]} class="shrink-0 gap-1">
					<StatusIcon class="size-3.5" aria-hidden="true" />
					{status.text}
				</Badge>
				<EntityId compact value={data.role.id} label={m.entity_id_role()} />
				{#if status.reason}
					<span class="min-w-0 text-xs break-words text-muted-foreground">{status.reason}</span>
				{/if}
			</div>
		{/snippet}
	</PageHeader>

	<!-- One column in DOM order (details, position, permissions, delete), so the role's level and
	     Move come right after the details on narrow screens. From xl the Position card is a side
	     column next to details and permissions; the 1fr row takes its extra height, so the details
	     never get a gap under them. -->
	{#key data.role.id}
		<div
			class="grid gap-4 sm:gap-5 @min-[64rem]:grid-cols-[minmax(0,1fr)_24rem] @min-[64rem]:grid-rows-[auto_1fr]"
		>
			<div class="min-w-0 @min-[64rem]:col-start-1 @min-[64rem]:row-start-1">
				<RoleDetailsCard
					roleId={data.role.id}
					bind:name={details.values.name}
					bind:description={details.values.description}
					restored={details.restored}
					onSaved={details.commit}
					onDiscard={details.discard}
					{isSystem}
					canEditName={editor.canEditName}
					canEditDescription={editor.canEditDescription}
					notice={detailsNotice}
					{cooldown}
				/>
			</div>

			<!-- Without the roles list it still names the user count and API rank; Move then stays
		     hidden, as its preview names the neighbouring levels from that list. -->
			<div
				class="min-w-0 @min-[64rem]:col-start-2 @min-[64rem]:row-span-2 @min-[64rem]:row-start-1 @min-[64rem]:self-start"
			>
				<RolePositionCard
					role={data.role}
					roles={data.roles}
					rolesLoadFailed={data.rolesLoadFailed}
					authority={data.authority}
					userCount={data.role.userCount}
					canMove={editor.canMove}
				/>
			</div>

			<div class="min-w-0 @min-[64rem]:col-start-1 @min-[64rem]:row-start-2">
				<RolePermissionsSection
					roleId={data.role.id}
					roleScope={data.role.scope}
					permissionGroups={data.permissionGroups}
					selectedPermissions={data.role.permissions}
					bind:dirty={permissionsDirty}
					canEditPermissions={editor.canEditPermissions}
					{grantsAllPermissions}
					readOnlyMessage={permissionsNotice}
					{cooldown}
					permissionsLoadFailed={data.permissionsLoadFailed}
					{grantable}
				/>
			</div>

			<!-- Shown for every custom role the caller can manage; while users still hold the role the
		     button stays disabled and the section says how many. -->
			{#if editor.showsDelete}
				<div class="min-w-0 @min-[64rem]:col-start-1 @min-[64rem]:row-start-3">
					<RoleDeleteSection
						roleId={data.role.id}
						roleName={data.role.name}
						{cooldown}
						blocked={!editor.canDelete}
						{permissionsDirty}
						userCount={data.role.userCount}
					/>
				</div>
			{/if}
		</div>
	{/key}
</div>
