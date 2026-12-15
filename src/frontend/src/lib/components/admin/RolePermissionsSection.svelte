<script lang="ts">
	import { ReadOnlyNotice } from '#lib/components/common/index.ts';
	import * as Card from '#lib/components/ui/card/index.ts';
	import * as Alert from '#lib/components/ui/alert/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { RolePermissionEditor } from '#lib/components/admin/index.ts';
	import { Loader2, Save, TriangleAlert } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import type { Cooldown } from '#lib/state/index.ts';
	import type { PermissionGroup, RoleScope } from '#lib/types/index.ts';
	import {
		formatRoleNamesAnd,
		getAssignablePermissionGroups,
		getDisplayedRolePermissions,
		getHiddenPlatformGroupNames,
		getRolePermissionsToSave
	} from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import { roleAuthorityErrorMessages } from './role-errors';

	interface Props {
		roleId: string;
		/**
		 * The role's scope: a tenant role lists no platform permission group and never saves a
		 * platform permission.
		 */
		roleScope: RoleScope;
		permissionGroups: PermissionGroup[];
		selectedPermissions: string[];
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
		selectedPermissions = $bindable(),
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
	let displayedPermissions = $derived(
		getDisplayedRolePermissions(selectedPermissions, assignableGroups, grantsAllPermissions)
	);
	let hiddenGroups = $derived(getHiddenPlatformGroupNames(permissionGroups, roleScope));

	let isSavingPermissions = $state(false);

	async function savePermissions() {
		isSavingPermissions = true;
		const { response, error } = await browserClient.PUT('/api/v1/admin/roles/{id}/permissions', {
			params: { path: { id: roleId } },
			body: {
				permissions: getRolePermissionsToSave(selectedPermissions, permissionGroups, roleScope)
			}
		});
		isSavingPermissions = false;

		if (response.ok) {
			toast.success(m.admin_roles_permissionsSaved());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_roles_permissionsSaveError(),
				messagesByCode: roleAuthorityErrorMessages
			});
		}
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
			disabled={!editable}
			grantable={editable ? grantable : null}
			onchange={(perms) => (selectedPermissions = perms)}
		/>
		{#if hiddenGroups.length > 0}
			<p class="text-xs text-muted-foreground">
				{m.admin_roles_platformGroupsHidden({ groups: formatRoleNamesAnd(hiddenGroups) })}
			</p>
		{/if}
		{#if editable}
			<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
				<Button
					class="min-h-11 w-full sm:w-auto"
					disabled={isSavingPermissions || cooldown.active}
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
			</div>
		{/if}
	</Card.Content>
</Card.Root>
