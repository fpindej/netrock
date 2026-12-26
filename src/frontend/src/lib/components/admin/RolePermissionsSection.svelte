<script lang="ts">
	import { ReadOnlyNotice } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import * as Alert from '#lib/components/ui/alert';
	import { Button } from '#lib/components/ui/button';
	import { RolePermissionEditor } from '#lib/components/admin';
	import { Loader2, Save, TriangleAlert } from '@lucide/svelte';
	import { runAccessAction } from './access-action';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import { beforeNavigate, goto, refreshAll, type BeforeNavigate } from '$app/navigation';
	import type { Cooldown } from '#lib/state';
	import type { PermissionGroup, RoleScope } from '#lib/types';
	import {
		formatRoleNamesAnd,
		getAssignablePermissionGroups,
		getDisplayedRolePermissions,
		getHiddenPlatformGroupNames,
		getRolePermissionsToSave
	} from '#lib/utils';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		roleId: string;
		/**
		 * The role's scope: a tenant role lists no platform permission group and never saves a
		 * platform permission.
		 */
		roleScope: RoleScope;
		permissionGroups: PermissionGroup[];
		selectedPermissions: string[];
		dirty?: boolean;
		canEditPermissions: boolean;
		/** The role implicitly grants every permission: all show checked and stay read-only. */
		grantsAllPermissions?: boolean;
		/**
		 * Explains why the caller may not edit the permissions; `undefined` exactly when they may.
		 * Required, so every consumer passes the reason explicitly.
		 */
		readOnlyMessage: string | undefined;
		cooldown: Cooldown;
		/**
		 * The permission list failed to load: a warning replaces the choices, and nothing can be
		 * saved until a reload succeeds.
		 */
		permissionsLoadFailed?: boolean;
		/**
		 * The permissions the caller may grant; any other one is locked with a reason. `null` when
		 * the permissions are read-only, so no row is marked. Required, so every consumer decides.
		 */
		grantable: ReadonlySet<string> | null;
	}

	let {
		roleId,
		roleScope,
		permissionGroups,
		selectedPermissions,
		dirty = $bindable(false),
		canEditPermissions,
		grantsAllPermissions = false,
		readOnlyMessage,
		cooldown,
		permissionsLoadFailed = false,
		grantable
	}: Props = $props();

	// A grants-all role is never editable here, so the all-checked display set cannot reach the
	// bound selection or the save request. Without the permission list there is nothing to choose
	// from, so the save action is withheld too.
	let editable = $derived(canEditPermissions && !grantsAllPermissions && !permissionsLoadFailed);
	let assignableGroups = $derived(getAssignablePermissionGroups(permissionGroups, roleScope));
	// Keep the original grants while editing so a refresh cannot silently overwrite a concurrent change.
	let draft = $state<{ base: string[]; values: string[] } | null>(null);
	let saved = $derived(getRolePermissionsToSave(selectedPermissions, permissionGroups, roleScope));
	let selection = $derived(draft?.values ?? saved);
	let added = $derived(selection.filter((p) => !saved.includes(p)));
	let removed = $derived(saved.filter((p) => !selection.includes(p)));
	let stale = $derived(
		draft &&
			(!editable ||
				draft.base.length !== saved.length ||
				draft.base.some((p) => !saved.includes(p)) ||
				[...added, ...removed].some((p) => !grantable?.has(p)))
	);
	$effect(() => {
		dirty = !!draft && (permissionsLoadFailed || added.length > 0 || removed.length > 0);
		if (!dirty && draft) draft = null;
	});
	let pending = $state.raw<BeforeNavigate | null>(null);
	beforeNavigate((navigation) => {
		if (!dirty) return;
		navigation.cancel();
		// Only a real unload can use the browser's built-in confirmation. A link
		// leaving the app has a destination and needs the same prompt as an internal link.
		if (navigation.to) pending = navigation;
	});

	function discardAndLeave() {
		const navigation = pending;
		if (!navigation?.to) return;
		pending = null;
		draft = null;
		dirty = false;
		if (navigation.type === 'popstate') history.go(navigation.delta);
		else if (navigation.willUnload) window.location.assign(navigation.to.url);
		// eslint-disable-next-line svelte/no-navigation-without-resolve -- Kit supplied the resolved URL.
		else void goto(navigation.to.url);
	}

	let displayedPermissions = $derived(
		getDisplayedRolePermissions(
			editable ? selection : saved,
			assignableGroups,
			grantsAllPermissions
		)
	);
	let hiddenGroups = $derived(getHiddenPlatformGroupNames(permissionGroups, roleScope));

	let isSavingPermissions = $state(false);

	async function savePermissions() {
		if (!draft || !dirty || stale || isSavingPermissions || cooldown.active) return;
		const submitted = { permissions: selection, expectedPermissions: draft.base };
		const succeeded = await runAccessAction(
			() =>
				browserClient.PUT('/api/v1/admin/roles/{id}/permissions', {
					params: { path: { id: roleId } },
					body: submitted
				}),
			{
				setBusy: (busy) => (isSavingPermissions = busy),
				cooldown,
				fallback: m.admin_roles_permissionsSaveError()
			}
		);
		if (!succeeded) return;
		// Keep the acknowledged values until fresh route data replaces this derived value.
		saved = submitted.permissions;
		draft = null;
		toast.success(m.admin_roles_permissionsSaved());
		await refreshAll();
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_roles_permissionsTitle()}</Card.Title>
		<Card.Description>{m.admin_roles_permissionsDescription()}</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-4">
		{#if permissionsLoadFailed}
			<Alert.Root>
				<TriangleAlert class="h-4 w-4" />
				<Alert.Description>{m.admin_warning_permissionsUnavailable()}</Alert.Description>
			</Alert.Root>
		{/if}
		{#if readOnlyMessage}
			<ReadOnlyNotice message={readOnlyMessage} />
		{/if}
		<RolePermissionEditor
			permissionGroups={assignableGroups}
			selected={displayedPermissions}
			disabled={!editable || isSavingPermissions || !!stale}
			grantable={editable ? grantable : null}
			onchange={(values) => (draft = { base: saved, values })}
		/>
		{#if hiddenGroups.length > 0}
			<p class="text-xs text-muted-foreground">
				{m.admin_roles_platformGroupsHidden({ groups: formatRoleNamesAnd(hiddenGroups) })}
			</p>
		{/if}
		{#if editable || dirty}
			{#if dirty}
				<div role="status" class="space-y-1 text-sm wrap-anywhere">
					{#if stale}
						<p>{m.admin_roles_permissionsStale()}</p>
					{:else}
						{#if added.length}<p>
								{m.admin_roles_grantPreview({ permissions: formatRoleNamesAnd(added) })}
							</p>{/if}
						{#if removed.length}<p>
								{m.admin_roles_revokePreview({ permissions: formatRoleNamesAnd(removed) })}
							</p>{/if}
					{/if}
				</div>
			{/if}
			<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
				{#if dirty}
					<Button
						variant="outline"
						class="min-h-11"
						disabled={isSavingPermissions}
						onclick={() => (draft = null)}
					>
						{m.common_discardChanges()}
					</Button>
				{/if}
				{#if editable}
					<Button
						class="min-h-11 w-full sm:w-auto"
						disabled={!dirty || !!stale || isSavingPermissions || cooldown.active}
						onclick={savePermissions}
					>
						{#if cooldown.active}
							{m.common_waitSeconds({ seconds: cooldown.remaining })}
						{:else if isSavingPermissions}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
							{m.admin_roles_savePermissions()}
						{:else}
							<Save class="me-2 h-4 w-4" />
							{m.admin_roles_savePermissions()}
						{/if}
					</Button>
				{/if}
			</div>
		{/if}
	</Card.Content>
</Card.Root>

<AlertDialog.Root
	open={!!pending}
	onOpenChange={(open) => {
		if (!open) pending = null;
	}}
>
	<AlertDialog.Content>
		<AlertDialog.Header>
			<AlertDialog.Title>{m.admin_roles_leavePermissions()}</AlertDialog.Title>
			<AlertDialog.Description>{m.admin_roles_leaveDescription()}</AlertDialog.Description>
		</AlertDialog.Header>
		<AlertDialog.Footer>
			<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
			<AlertDialog.Action class="min-h-11" onclick={discardAndLeave}>
				{m.common_discardChanges()}
			</AlertDialog.Action>
		</AlertDialog.Footer>
	</AlertDialog.Content>
</AlertDialog.Root>
