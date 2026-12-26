<script lang="ts">
	import { AccountInfoCard, UserManagementCard } from '#lib/components/admin';
	import type { AdminUser, User, UserRoleAssignment } from '#lib/types';
	import { hasPermission, Permissions } from '#lib/utils';
	import { createCooldown } from '#lib/state';

	interface Props {
		user: AdminUser;
		/**
		 * What the caller may do with the user, from the server's role-assignment read model;
		 * `null` when it failed to load, which locks every role and account action.
		 */
		assignment: UserRoleAssignment | null;
		currentUser: User;
	}

	let { user, assignment, currentUser }: Props = $props();

	const cooldown = createCooldown();

	let piiMasked = $derived(!hasPermission(currentUser, Permissions.Users.ViewPii));
</script>

<div class="grid items-start gap-5 xl:grid-cols-2">
	<AccountInfoCard
		{user}
		canManage={assignment?.canManage ?? false}
		canManageTwoFactor={assignment?.canManageTwoFactor ?? false}
		{piiMasked}
		{cooldown}
	/>
	<UserManagementCard {user} {assignment} {cooldown} />
</div>
