<script lang="ts">
	import type { AdminRole } from '#lib/types';
	import { isCallerRankRole, type RoleDropTarget } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import type { RoleLadderDrag } from './role-drag';
	import RoleDropZone from './RoleDropZone.svelte';
	import RoleLadderItem from './RoleLadderItem.svelte';
	import RoleLadderRow from './RoleLadderRow.svelte';
	import RoleLevelGroup from './RoleLevelGroup.svelte';
	import RoleLevelNode from './RoleLevelNode.svelte';

	interface Props {
		/** The roles of one level (equal rank), in the server's order. */
		roles: AdminRole[];
		/** The rank whose held roles get the "You" pin (see `getCallerPinRank`). */
		pinRank?: number;
		/** Opens the Move dialog for a role (see `RoleLadderItem`). */
		onMove?: (role: AdminRole) => void;
		/** The drag on the ladder, on a mouse only (see `RoleLadderItem`). */
		drag?: RoleLadderDrag;
		/** The "Join this level" place while a role is dragged, if the level takes a drop. */
		dropTarget?: RoleDropTarget;
	}

	let { roles, pinRank, onMove, drag, dropTarget }: Props = $props();

	let pinned = $derived(roles.some((role) => isCallerRankRole(role, pinRank)));
</script>

<RoleLadderRow>
	{#snippet node()}
		<RoleLevelNode {pinned} />
	{/snippet}

	<RoleDropZone
		target={dropTarget}
		active={dropTarget !== undefined && drag?.hovered === dropTarget.index}
		label={m.admin_roles_dropJoinLevel()}
	>
		<RoleLevelGroup {roles} tieNote={m.admin_roles_sameLevel()}>
			{#snippet item(role)}
				<RoleLadderItem {role} {pinRank} {onMove} {drag} />
			{/snippet}
		</RoleLevelGroup>
	</RoleDropZone>
</RoleLadderRow>
