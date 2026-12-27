<script lang="ts">
	import type { Snippet } from 'svelte';
	import { WorkspaceGrid } from '#lib/components/common';
	import {
		AuditTrailCard,
		AccountActions,
		OperatorRecoveryCard,
		AccountInfoCard,
		UserManagementCard
	} from '#lib/components/admin';
	import type { AdminUser, OperatorRecovery, User, UserRoleAssignment } from '#lib/types';
	import { hasPermission, Permissions } from '#lib/utils';
	import { createCooldown } from '#lib/state';

	interface Props {
		header?: Snippet;
		user: AdminUser;
		/**
		 * What the caller may do with the user, from the server's role-assignment read model;
		 * `null` when it failed to load, which locks every role and account action.
		 */
		assignment: UserRoleAssignment | null;
		currentUser: User;
		recovery?: OperatorRecovery;
	}

	let { user, assignment, recovery, currentUser, header: heading }: Props = $props();

	const cooldown = createCooldown();

	let piiMasked = $derived(!hasPermission(currentUser, Permissions.Users.ViewPii));
</script>

{#snippet actions()}
	{#if assignment && recovery && user.isLockedOut}
		{#key typeof recovery === 'string' ? recovery : recovery.lockId}
			<OperatorRecoveryCard {user} {recovery} {cooldown} />
		{/key}
	{:else}
		<AccountActions {user} canManage={assignment?.canManage ?? false} {cooldown} />
	{/if}
{/snippet}

<WorkspaceGrid
	belowSecondary={(assignment?.canManage && !user.requiresOperatorRecovery) || recovery
		? actions
		: undefined}
>
	{#snippet header()}{@render heading?.()}{/snippet}
	{#snippet primary()}
		<AccountInfoCard
			{user}
			canManage={assignment?.canManage ?? false}
			canManageTwoFactor={assignment?.canManageTwoFactor ?? false}
			{piiMasked}
			{cooldown}
		/>
	{/snippet}
	{#snippet secondary()}
		<UserManagementCard {user} {assignment} {cooldown} />
	{/snippet}
	{#snippet belowPrimary()}
		<!-- Without an assignment the audit endpoint decides whether the trail is visible. -->
		<AuditTrailCard userId={user.id} canView={assignment?.canViewAuditTrail ?? true} />
	{/snippet}
</WorkspaceGrid>
