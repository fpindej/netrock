<script lang="ts">
	import { Badge } from '$lib/components/ui/badge';
	import { Separator } from '$lib/components/ui/separator';
	import {
		RoleDetailsCard,
		RolePermissionsSection,
		RoleDeleteSection
	} from '$lib/components/admin';
	import { createCooldown } from '$lib/state';
	import { setDynamicLabel, clearDynamicLabel } from '$lib/state/breadcrumb.svelte';
	import {
		formatBuiltInTenantRoleRanks,
		getRoleEditorState,
		hasPermission,
		isPlatformScope,
		Permissions
	} from '$lib/utils';
	import type { RoleDetailsNotice, RolePermissionsNotice } from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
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

	let grantsAllPermissions = $derived(data.role?.grantsAllPermissions ?? false);
	let isSystem = $derived(data.role?.isSystem ?? false);
	let isPlatform = $derived(isPlatformScope(data.role?.scope));
	let editor = $derived(
		getRoleEditorState({
			hasRolesManage: hasPermission(data.user, Permissions.Roles.Manage),
			canManage: data.role?.canManage ?? false,
			canEditDescription: data.role?.canEditDescription ?? false,
			grantsAllPermissions,
			isSystem,
			userCount: data.role?.userCount ?? 0
		})
	);
	let detailsNotice = $derived(
		editor.detailsNotice ? detailsNoticeMessages[editor.detailsNotice]() : undefined
	);
	let permissionsNotice = $derived(
		editor.permissionsNotice ? permissionsNoticeMessages[editor.permissionsNotice]() : undefined
	);

	let builtInRanks = $derived(formatBuiltInTenantRoleRanks(data.roles));

	let roleName = $state(data.role?.name ?? '');
	let roleDescription = $state(data.role?.description ?? '');
	let roleRank = $state<number | null>(data.role?.rank ?? 0);
	let selectedPermissions = $state<string[]>(data.role?.permissions ?? []);

	const cooldown = createCooldown();

	$effect(() => {
		setDynamicLabel(data.role?.name ?? '');
		return () => clearDynamicLabel();
	});
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: data.role?.name ?? m.meta_adminRoles_title() })}</title>
</svelte:head>

<div class="space-y-6">
	<div class="space-y-1">
		<div class="flex flex-wrap items-center gap-3">
			{#if isSystem}
				<Badge variant="outline">{m.admin_roles_system()}</Badge>
			{/if}
			{#if isPlatform}
				<Badge variant="outline">{m.admin_roles_platform()}</Badge>
			{/if}
			<Badge variant="outline">{m.admin_roles_rankBadge({ rank: data.role?.rank ?? 0 })}</Badge>
			<span class="text-sm text-muted-foreground">
				{m.admin_roles_userCountLabel({ count: data.role?.userCount ?? 0 })}
			</span>
		</div>
	</div>
	<Separator />

	<RoleDetailsCard
		roleId={data.role?.id ?? ''}
		bind:name={roleName}
		bind:description={roleDescription}
		bind:rank={roleRank}
		{isSystem}
		canEditName={editor.canEditName}
		canEditDescription={editor.canEditDescription}
		canEditRank={editor.canEditRank}
		{builtInRanks}
		notice={detailsNotice}
		{cooldown}
	/>

	<RolePermissionsSection
		roleId={data.role?.id ?? ''}
		roleScope={data.role?.scope}
		permissionGroups={data.permissionGroups}
		bind:selectedPermissions
		canEditPermissions={editor.canEditPermissions}
		{grantsAllPermissions}
		readOnlyMessage={permissionsNotice}
		{cooldown}
		permissionsLoadFailed={data.permissionsLoadFailed}
	/>

	{#if editor.canDelete}
		<RoleDeleteSection roleId={data.role?.id ?? ''} {cooldown} />
	{/if}
</div>
