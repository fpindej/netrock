<script lang="ts">
	import { Badge } from '$lib/components/ui/badge';
	import { Separator } from '$lib/components/ui/separator';
	import {
		RoleDetailsCard,
		RolePermissionsSection,
		RoleDeleteSection,
		RolePositionCard
	} from '$lib/components/admin';
	import { CircleCheck, Eye, Lock } from '@lucide/svelte';
	import { createCooldown } from '$lib/state';
	import { setDynamicLabel, clearDynamicLabel } from '$lib/state/breadcrumb.svelte';
	import {
		getGrantablePermissions,
		getRoleDetailStatus,
		getRoleEditorState,
		hasPermission,
		isPlatformScope,
		Permissions,
		ROLE_STATUS_BADGE_VARIANTS
	} from '$lib/utils';
	import type { RoleDetailsNotice, RolePermissionsNotice, RoleStatus } from '$lib/utils';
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
	let hasRolesManage = $derived(hasPermission(data.user, Permissions.Roles.Manage));
	let editor = $derived(
		getRoleEditorState({
			hasRolesManage,
			canManage: data.role?.canManage ?? false,
			canEditDescription: data.role?.canEditDescription ?? false,
			grantsAllPermissions,
			isSystem,
			userCount: data.role?.userCount ?? 0,
			positionChangeable: (data.role?.rankRange ?? null) !== null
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
		getGrantablePermissions(editor.canEditPermissions, data.role?.grantablePermissions)
	);

	/** The caller's standing on this role: the roles page pill and reason, from the server flags. */
	let status = $derived(getRoleDetailStatus(data.role ?? {}, hasRolesManage));
	const statusIcons: Record<RoleStatus, typeof Lock> = {
		viewOnly: Eye,
		canManage: CircleCheck,
		locked: Lock
	};
	let StatusIcon = $derived(statusIcons[status.status]);

	let roleName = $state(data.role?.name ?? '');
	let roleDescription = $state(data.role?.description ?? '');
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
	<!-- The title and its badges sit together above the rule, as on user detail. A long unbroken
	     role name wraps instead of overflowing. -->
	<div class="space-y-2">
		<h3 class="text-lg font-medium [overflow-wrap:anywhere]">{data.role?.name ?? ''}</h3>
		<div class="flex flex-wrap items-center gap-x-3 gap-y-2">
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
			{#if status.reason}
				<span class="min-w-0 text-xs break-words text-muted-foreground">{status.reason}</span>
			{/if}
		</div>
	</div>
	<Separator />

	<!-- One column in DOM order (details, position, permissions, delete), so the role's level and
	     Move come right after the details on narrow screens. From xl the Position card is a side
	     column next to details and permissions; the 1fr row takes its extra height, so the details
	     never get a gap under them. -->
	<div class="grid gap-6 xl:grid-cols-[minmax(0,1fr)_24rem] xl:grid-rows-[auto_1fr]">
		<div class="min-w-0 xl:col-start-1 xl:row-start-1">
			<RoleDetailsCard
				roleId={data.role?.id ?? ''}
				bind:name={roleName}
				bind:description={roleDescription}
				{isSystem}
				canEditName={editor.canEditName}
				canEditDescription={editor.canEditDescription}
				notice={detailsNotice}
				{cooldown}
			/>
		</div>

		<!-- Without the roles list it still names the user count and API rank; Move then stays
		     hidden, as its preview names the neighbouring levels from that list. -->
		<div class="min-w-0 xl:col-start-2 xl:row-span-2 xl:row-start-1 xl:self-start">
			<RolePositionCard
				role={data.role ?? {}}
				roles={data.roles}
				rolesLoadFailed={data.rolesLoadFailed}
				authority={data.authority}
				userCount={data.role?.userCount ?? 0}
				canMove={editor.canMove}
			/>
		</div>

		<div class="min-w-0 xl:col-start-1 xl:row-start-2">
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
				{grantable}
			/>
		</div>

		<!-- Shown for every custom role the caller can manage; while users still hold the role the
		     button stays disabled and the section says how many. -->
		{#if editor.showsDelete}
			<div class="min-w-0 xl:col-start-1 xl:row-start-3">
				<RoleDeleteSection
					roleId={data.role?.id ?? ''}
					{cooldown}
					blocked={!editor.canDelete}
					userCount={data.role?.userCount ?? 0}
				/>
			</div>
		{/if}
	</div>
</div>
