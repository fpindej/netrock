<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import * as Alert from '#lib/components/ui/alert/index.ts';
	import {
		RoleManagement,
		AccountActions,
		RankRelationBanner
	} from '#lib/components/admin/index.ts';
	import { TriangleAlert } from '@lucide/svelte';
	import type { AdminUser, UserRoleAssignment } from '#lib/types/index.ts';
	import type { Cooldown } from '#lib/state/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		user: AdminUser;
		/** What the caller may do with the user, from the server; `null` when it failed to load. */
		assignment: UserRoleAssignment | null;
		cooldown: Cooldown;
	}

	let { user, assignment, cooldown }: Props = $props();
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_userDetail_roleManagement()}</Card.Title>
		<Card.Description>{m.admin_userDetail_roleManagementDescription()}</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-4">
		{#if assignment}
			<RankRelationBanner {assignment} />
		{:else}
			<Alert.Root role="status">
				<TriangleAlert class="h-4 w-4" aria-hidden="true" />
				<Alert.Description>{m.admin_userDetail_assignmentUnavailable()}</Alert.Description>
			</Alert.Root>
		{/if}

		<div>
			<RoleManagement {user} {assignment} {cooldown} />
			<AccountActions {user} canManage={assignment?.canManage ?? false} {cooldown} />
		</div>
	</Card.Content>
</Card.Root>
