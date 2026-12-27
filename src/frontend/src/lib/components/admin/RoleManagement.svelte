<script lang="ts">
	import { Badge } from '#lib/components/ui/badge';
	import { ReadOnlyNotice } from '#lib/components/common';
	import { runAccessAction } from './access-action';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import type { AdminUser, UserRoleAssignment } from '#lib/types';
	import type { Cooldown } from '#lib/state';
	import { isPlatformScoped, needsAssignRolesNote } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import AssignRoleSelect from './AssignRoleSelect.svelte';
	import CurrentRoleRow from './CurrentRoleRow.svelte';

	interface Props {
		user: AdminUser;
		/**
		 * What the caller may do with the user's roles, from the server; `null` when it failed to
		 * load, so the roles are listed by name only and nothing can be changed.
		 */
		assignment: UserRoleAssignment | null;
		cooldown: Cooldown;
	}

	let { user, assignment, cooldown }: Props = $props();

	let currentRoles = $derived(assignment?.currentRoles.filter(isPlatformScoped) ?? []);
	let isRemovingRole = $state<string | null>(null);

	async function removeRole(roleId: string) {
		const succeeded = await runAccessAction(
			() =>
				browserClient.DELETE('/api/v1/admin/users/{id}/role-assignments/{roleId}', {
					params: { path: { id: user.id, roleId } }
				}),
			{
				setBusy: (busy) => (isRemovingRole = busy ? roleId : null),
				cooldown,
				fallback: m.admin_userDetail_roleRemoveError()
			}
		);
		if (!succeeded) return;
		toast.success(m.admin_userDetail_roleRemoved());
		await refreshAll();
	}
</script>

<div>
	<p id="current-roles-heading" class="mb-2 text-sm font-medium">
		{m.admin_userDetail_currentRoles()}
	</p>
	{#if assignment && needsAssignRolesNote(assignment)}
		<!-- The rows say Locked under a success banner; this says why, once, above them. -->
		<div class="mb-2">
			<ReadOnlyNotice message={m.admin_userDetail_reasonAssignRolesNotHeld()} />
		</div>
	{/if}
	{#if assignment}
		{#if currentRoles.length > 0}
			<ul class="space-y-2" aria-labelledby="current-roles-heading">
				{#each currentRoles as role (role.id)}
					<CurrentRoleRow
						{role}
						removing={isRemovingRole === role.id}
						disabled={isRemovingRole !== null || cooldown.active}
						onremove={removeRole}
					/>
				{/each}
			</ul>
		{:else}
			<p class="text-sm text-muted-foreground">{m.admin_userDetail_noRoles()}</p>
		{/if}
	{:else}
		<!-- Without the role assignment, the user's role names are all that is known. -->
		<div class="flex flex-wrap gap-2">
			{#each user.roles as role (role)}
				<Badge variant="secondary" class="py-1 text-sm [overflow-wrap:anywhere]">{role}</Badge>
			{:else}
				<span class="text-sm text-muted-foreground">{m.admin_userDetail_noRoles()}</span>
			{/each}
		</div>
	{/if}
</div>

{#if assignment?.canAssignRoles}
	<AssignRoleSelect
		userId={user.id}
		roles={assignment.assignableRoles}
		callerRank={assignment.callerRank}
		{cooldown}
	/>
	{#if !user.emailConfirmed}
		<p class="mt-2 text-xs text-muted-foreground">{m.admin_userDetail_verifiedEmailNote()}</p>
	{/if}
{/if}
