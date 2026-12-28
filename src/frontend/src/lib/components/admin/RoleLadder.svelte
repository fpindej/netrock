<script lang="ts">
	import { EmptyState } from '#lib/components/common';
	import { Shield } from '@lucide/svelte';
	import RoleDragSurface from './RoleDragSurface.svelte';
	import { createCooldown, type Cooldown } from '#lib/state';
	import type { AdminRole, CallerRoleAuthority } from '#lib/types';
	import {
		getCallerPinRank,
		getRoleDropTargets,
		getRoleLadderLevels,
		getYouAreHerePlacement
	} from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import NoAuthorityLevel from './NoAuthorityLevel.svelte';
	import RoleLadderSection from './RoleLadderSection.svelte';
	import YouAreHereMarker from './YouAreHereMarker.svelte';

	interface Props {
		/** The roles list, in the server's order (rank descending, then name). */
		roles: AdminRole[];
		/**
		 * The caller authority, or null when it did not load: then there is no marker and only
		 * the highest held roles get the "You" pin.
		 */
		authority: CallerRoleAuthority | null;
		/**
		 * Opens the Move dialog for a role; without it no role shows a Move button. With it, on a
		 * mouse, the roles with Move can also be dragged to a new place.
		 */
		onMove?: (role: AdminRole) => void;
		/**
		 * The rate-limit cooldown of moves, shared with the Move dialog so a limit hit by one way
		 * of moving holds the other too. No drag starts while it runs.
		 */
		cooldown?: Cooldown;
	}

	let { roles, authority, onMove, cooldown = createCooldown() }: Props = $props();

	let levels = $derived(getRoleLadderLevels(roles));
	let placement = $derived(authority ? getYouAreHerePlacement(levels, authority.rank) : undefined);
	let pinRank = $derived(getCallerPinRank(roles, authority));
	let markerIndex = $derived(placement?.section === 'platform' ? placement.index : undefined);
	let markerAfterNoAuthority = $derived(placement?.section === 'noAuthority');
</script>

{#if levels.platform.length === 0 && levels.noAuthority.length === 0}
	<EmptyState icon={Shield} message={m.admin_roles_noResults()} />
{:else}
	<RoleDragSurface
		enabled={!!onMove}
		{cooldown}
		targets={(options) => getRoleDropTargets(options, roles)}
	>
		{#snippet children(ladderDrag)}
			<RoleLadderSection
				title={m.admin_roles_platformScope()}
				hint={m.admin_roles_platformScopeHint()}
				listLabel={m.admin_roles_platformLadderLabel()}
				levels={levels.platform}
				markerAuthority={markerIndex !== undefined ? (authority ?? undefined) : undefined}
				{markerIndex}
				{pinRank}
				{onMove}
				drag={ladderDrag}
			>
				{#snippet footer()}
					<NoAuthorityLevel
						roles={levels.noAuthority}
						{pinRank}
						{onMove}
						drag={ladderDrag}
						last={!markerAfterNoAuthority}
					/>
					{#if markerAfterNoAuthority && authority}
						<YouAreHereMarker {authority} last />
					{/if}
				{/snippet}
			</RoleLadderSection>
		{/snippet}
	</RoleDragSurface>
{/if}
