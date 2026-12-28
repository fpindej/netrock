<script lang="ts">
	import type { Snippet } from 'svelte';
	import { RoleLadderRow, RoleLevelGroup, RoleLevelNode } from '#lib/components/admin';
	import type { WorkspaceRole } from '#lib/types';
	import { groupRolesIntoLevels } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import WorkspaceRoleCard from './WorkspaceRoleCard.svelte';

	interface Props {
		/** The workspace roles, in the server's order; levels follow `rank`, never shown as a number. */
		roles: WorkspaceRole[];
		/** The caller's affordances for one role, rendered in its card. */
		actions: Snippet<[WorkspaceRole]>;
	}

	let { roles, actions }: Props = $props();

	let levels = $derived(groupRolesIntoLevels(roles));
</script>

<!-- The platform ladder's rail, nodes and tie groups, highest level first. The consumer shows the
     empty state, as owners and members word it differently. -->
<ol aria-label={m.workspace_roles_ladderLabel()}>
	{#each levels as level, index (level[0]?.id)}
		{@const last = index === levels.length - 1}
		<RoleLadderRow rail={last ? 'end' : 'full'} class={last ? 'pb-0' : undefined}>
			{#snippet node()}
				<RoleLevelNode />
			{/snippet}
			<RoleLevelGroup roles={level} tieNote={m.workspace_roles_sameLevel()}>
				{#snippet item(role)}
					<WorkspaceRoleCard {role} {actions} />
				{/snippet}
			</RoleLevelGroup>
		</RoleLadderRow>
	{/each}
</ol>
