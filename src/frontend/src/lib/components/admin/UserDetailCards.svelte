<script lang="ts">
	import { AccountInfoCard, UserManagementCard } from '#lib/components/admin/index.ts';
	import type { AdminUser, User, UserRoleAssignment } from '#lib/types/index.ts';
	import { hasPermission, Permissions } from '#lib/utils/index.ts';
	import { createCooldown } from '#lib/state/index.ts';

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

<div class="grid gap-6 lg:grid-cols-2">
	<AccountInfoCard
		{user}
		canManage={assignment?.canManage ?? false}
		canManageTwoFactor={assignment?.canManageTwoFactor ?? false}
		{piiMasked}
		{cooldown}
	/>
	<UserManagementCard {user} {assignment} {cooldown} />
</div>
