<script lang="ts">
	import type { AdminRole } from '#lib/types/index.ts';
	import { isCallerRankRole } from '#lib/utils/index.ts';
	import { MapPin } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import type { RoleLadderDrag } from './role-drag';
	import RoleDropZone from './RoleDropZone.svelte';
	import RoleLadderItem from './RoleLadderItem.svelte';
	import RoleLadderRow from './RoleLadderRow.svelte';

	interface Props {
		/** The tenant roles at the bottom of the ladder; the level shows even when empty. */
		roles: AdminRole[];
		/** The rank whose held roles get the "You" pin (see `getCallerPinRank`). */
		pinRank?: number;
		/** Opens the Move dialog for a role (see `RoleLadderItem`). */
		onMove?: (role: AdminRole) => void;
		/** Whether this is the last row, so the rail ends here (the marker can follow it). */
		last?: boolean;
		/** The drag on the ladder, on a mouse only (see `RoleLadderItem`). */
		drag?: RoleLadderDrag;
	}

	let { roles, pinRank, onMove, last = true, drag }: Props = $props();

	let dropTarget = $derived(drag?.targets.noAuthority);

	let pinned = $derived(roles.some((role) => isCallerRankRole(role, pinRank)));
</script>

<!-- The bottom level of the ladder: roles that outrank no one, where every new role starts. -->
<RoleLadderRow rail={last ? 'end' : 'full'} class={last ? 'pb-0' : undefined}>
	{#snippet node()}
		{#if pinned}
			<span
				class="flex size-6 items-center justify-center rounded-full bg-primary text-primary-foreground ring-4 ring-background"
			>
				<MapPin class="size-3.5" />
			</span>
		{:else}
			<span class="size-6 rounded-full border-2 border-dashed bg-background"></span>
		{/if}
	{/snippet}

	<RoleDropZone
		target={dropTarget}
		active={dropTarget !== undefined && drag?.hovered === dropTarget.index}
		label={m.admin_roles_placementJoin({ roles: m.admin_roles_noAuthority() })}
	>
		<div class="@container rounded-xl border border-dashed p-3 sm:p-4">
			<div class="flex flex-wrap items-baseline justify-between gap-x-4 gap-y-1">
				<h5 class="font-semibold">{m.admin_roles_noAuthority()}</h5>
				<p class="text-xs text-muted-foreground">{m.admin_roles_noAuthorityStart()}</p>
			</div>
			<p class="text-sm break-words text-muted-foreground">{m.admin_roles_noAuthorityBody()}</p>
			{#if roles.length > 0}
				<ul
					class="mt-3 grid gap-2 sm:gap-3 @2xl:grid-cols-2"
					aria-label={m.admin_roles_noAuthority()}
				>
					{#each roles as role (role.id)}
						<li class="min-w-0"><RoleLadderItem {role} {pinRank} {onMove} {drag} /></li>
					{/each}
				</ul>
			{/if}
		</div>
	</RoleDropZone>
</RoleLadderRow>
