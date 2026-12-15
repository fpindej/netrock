<script lang="ts">
	import { Equal, MapPin } from '@lucide/svelte';
	import type { AdminRole } from '#lib/types/index.ts';
	import { isCallerRankRole, type RoleDropTarget } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import type { RoleLadderDrag } from './role-drag';
	import RoleDropZone from './RoleDropZone.svelte';
	import RoleLadderItem from './RoleLadderItem.svelte';
	import RoleLadderRow from './RoleLadderRow.svelte';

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
	let tied = $derived(roles.length > 1);
</script>

<RoleLadderRow>
	{#snippet node()}
		{#if pinned}
			<span
				class="flex size-6 items-center justify-center rounded-full bg-primary text-primary-foreground ring-4 ring-background"
			>
				<MapPin class="size-3.5" />
			</span>
		{:else}
			<span class="flex size-6 items-center justify-center">
				<span class="size-2.5 rounded-full bg-muted-foreground/60 ring-4 ring-background"></span>
			</span>
		{/if}
	{/snippet}

	<RoleDropZone
		target={dropTarget}
		active={dropTarget !== undefined && drag?.hovered === dropTarget.index}
		label={m.admin_roles_dropJoinLevel()}
	>
		{#if tied}
			<!-- Roles on one level share a dashed group: order among them does not exist. -->
			<div class="@container rounded-xl border border-dashed p-2 sm:p-3">
				<ul class="grid gap-2 sm:gap-3 @2xl:grid-cols-2">
					{#each roles as role (role.id)}
						<li class="min-w-0"><RoleLadderItem {role} {pinRank} {onMove} {drag} /></li>
					{/each}
				</ul>
				<p class="mt-2 flex items-center gap-1.5 px-1 text-xs text-muted-foreground">
					<Equal class="size-3.5 shrink-0" aria-hidden="true" />
					{m.admin_roles_sameLevel()}
				</p>
			</div>
		{:else}
			{#each roles as role (role.id)}
				<RoleLadderItem {role} {pinRank} {onMove} {drag} />
			{/each}
		{/if}
	</RoleDropZone>
</RoleLadderRow>
