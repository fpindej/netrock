<script lang="ts">
	import { Badge } from '#lib/components/ui/badge/index.ts';
	import { ReadOnlyNotice } from '#lib/components/common/index.ts';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import type { AdminUser, UserRoleAssignment } from '#lib/types/index.ts';
	import type { Cooldown } from '#lib/state/index.ts';
	import { needsAssignRolesNote } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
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

	let isRemovingRole = $state<string | null>(null);

	async function removeRole(role: string) {
		isRemovingRole = role;
		const { response, error } = await browserClient.DELETE(
			'/api/v1/admin/users/{id}/roles/{role}',
			{
				params: { path: { id: user.id, role } }
			}
		);
		isRemovingRole = null;

		if (response.ok) {
			toast.success(m.admin_userDetail_roleRemoved());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_userDetail_roleRemoveError(),
				messagesByCode: {
					admin_last_role_holder: m.admin_userDetail_lastRoleHolder
				}
			});
		}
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
		{#if assignment.currentRoles.length > 0}
			<ul class="space-y-2" aria-labelledby="current-roles-heading">
				{#each assignment.currentRoles as role (role.id)}
					<CurrentRoleRow
						{role}
						removing={isRemovingRole === role.name}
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
