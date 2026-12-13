<script lang="ts">
	import type { Snippet } from 'svelte';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import * as m from '$lib/paraglide/messages';
	import RoleLadderItem from './RoleLadderItem.svelte';
	import RoleLadderRow from './RoleLadderRow.svelte';
	import YouAreHereMarker from './YouAreHereMarker.svelte';

	interface Props {
		title: string;
		hint: string;
		/** The accessible name of the section's list. */
		listLabel: string;
		roles: AdminRole[];
		/** Shows the "Rank" column label beside the title (the top section only). */
		showRankLabel?: boolean;
		/** The caller authority when the marker sits in this section. */
		markerAuthority?: CallerRoleAuthority;
		/** The index of `roles` the marker is inserted before (`roles.length` for last). */
		markerIndex?: number;
		/** The rank whose held roles get the "Your rank" pin (see `getCallerPinRank`). */
		pinRank?: number;
		/** Rows after the roles, such as the rank 0 slot. */
		footer?: Snippet;
	}

	let {
		title,
		hint,
		listLabel,
		roles,
		showRankLabel = false,
		markerAuthority,
		markerIndex = 0,
		pinRank,
		footer
	}: Props = $props();
</script>

<section>
	<RoleLadderRow element="div">
		{#snippet rank()}
			{#if showRankLabel}
				<span class="text-xs font-semibold tracking-wider text-muted-foreground uppercase">
					{m.admin_roles_rank()}
				</span>
			{/if}
		{/snippet}
		<h4 class="pt-3 text-xs font-semibold tracking-wider text-muted-foreground uppercase">
			{title}
		</h4>
		<p class="text-sm break-words text-muted-foreground">{hint}</p>
	</RoleLadderRow>

	<ol aria-label={listLabel}>
		{#each roles as role, index (role.id)}
			{#if markerAuthority && index === markerIndex}
				<YouAreHereMarker authority={markerAuthority} />
			{/if}
			<RoleLadderItem {role} {pinRank} />
		{/each}
		{#if markerAuthority && markerIndex >= roles.length}
			<YouAreHereMarker authority={markerAuthority} />
		{/if}
		{@render footer?.()}
	</ol>
</section>
