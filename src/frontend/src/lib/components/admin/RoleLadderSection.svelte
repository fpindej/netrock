<script lang="ts">
	import type { Snippet } from 'svelte';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import type { RoleLevel } from '$lib/utils';
	import RoleLadderLevel from './RoleLadderLevel.svelte';
	import RoleLadderRow from './RoleLadderRow.svelte';
	import YouAreHereMarker from './YouAreHereMarker.svelte';

	interface Props {
		title: string;
		hint: string;
		/** The accessible name of the section's list. */
		listLabel: string;
		/** The section's levels, highest first. */
		levels: RoleLevel[];
		/** The caller authority when the marker sits in this section. */
		markerAuthority?: CallerRoleAuthority;
		/** The number of levels above the marker (`levels.length` for last). */
		markerIndex?: number;
		/** The rank whose held roles get the "You" pin (see `getCallerPinRank`). */
		pinRank?: number;
		/** Opens the Move dialog for a role (see `RoleLadderItem`). */
		onMove?: (role: AdminRole) => void;
		/** Rows after the levels, such as the No authority level. */
		footer?: Snippet;
	}

	let {
		title,
		hint,
		listLabel,
		levels,
		markerAuthority,
		markerIndex = 0,
		pinRank,
		onMove,
		footer
	}: Props = $props();
</script>

<section>
	<RoleLadderRow element="div">
		<h4 class="pt-3 text-xs font-semibold tracking-wider text-muted-foreground uppercase">
			{title}
		</h4>
		<p class="text-sm break-words text-muted-foreground">{hint}</p>
	</RoleLadderRow>

	<ol aria-label={listLabel}>
		{#each levels as level, index (level[0]?.id)}
			{#if markerAuthority && index === markerIndex}
				<YouAreHereMarker authority={markerAuthority} />
			{/if}
			<RoleLadderLevel roles={level} {pinRank} {onMove} />
		{/each}
		{#if markerAuthority && markerIndex >= levels.length}
			<YouAreHereMarker authority={markerAuthority} />
		{/if}
		{@render footer?.()}
	</ol>
</section>
