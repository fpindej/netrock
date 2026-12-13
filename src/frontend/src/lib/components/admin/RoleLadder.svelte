<script lang="ts">
	import { EmptyState } from '$lib/components/common';
	import { Shield } from '@lucide/svelte';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import { getCallerPinRank, getRoleLadderLevels, getYouAreHerePlacement } from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
	import NoAuthorityLevel from './NoAuthorityLevel.svelte';
	import RoleLadderSection from './RoleLadderSection.svelte';
	import RoleScopeBoundary from './RoleScopeBoundary.svelte';
	import YouAreHereMarker from './YouAreHereMarker.svelte';

	interface Props {
		/** The roles list, in the server's order (rank descending, then name). */
		roles: AdminRole[];
		/**
		 * The caller authority, or null when it did not load: then there is no marker and only
		 * the highest held roles get the "You" pin.
		 */
		authority: CallerRoleAuthority | null;
		/** Opens the Move dialog for a role; without it no role shows a Move button. */
		onMove?: (role: AdminRole) => void;
	}

	let { roles, authority, onMove }: Props = $props();

	let levels = $derived(getRoleLadderLevels(roles));
	let placement = $derived(
		authority ? getYouAreHerePlacement(levels, authority.rank ?? 0) : undefined
	);
	let pinRank = $derived(getCallerPinRank(roles, authority));
	let hasPlatform = $derived(levels.platform.length > 0);
	let markerAfterNoAuthority = $derived(placement?.section === 'noAuthority');

	/** The marker index for a section, or undefined when the marker is elsewhere. */
	function markerIndexFor(section: 'platform' | 'tenant'): number | undefined {
		return placement && placement.section === section ? placement.index : undefined;
	}
</script>

{#if roles.length === 0}
	<EmptyState icon={Shield} message={m.admin_roles_noResults()} />
{:else}
	<div class="min-w-0">
		{#if hasPlatform}
			<RoleLadderSection
				title={m.admin_roles_platformScope()}
				hint={m.admin_roles_platformScopeHint()}
				listLabel={m.admin_roles_platformLadderLabel()}
				levels={levels.platform}
				markerAuthority={markerIndexFor('platform') !== undefined
					? (authority ?? undefined)
					: undefined}
				markerIndex={markerIndexFor('platform')}
				{pinRank}
				{onMove}
			/>
			<RoleScopeBoundary />
		{/if}
		<RoleLadderSection
			title={m.admin_roles_tenantScope()}
			hint={m.admin_roles_tenantScopeHint()}
			listLabel={m.admin_roles_tenantLadderLabel()}
			levels={levels.tenant}
			markerAuthority={markerIndexFor('tenant') !== undefined
				? (authority ?? undefined)
				: undefined}
			markerIndex={markerIndexFor('tenant')}
			{pinRank}
			{onMove}
		>
			{#snippet footer()}
				<NoAuthorityLevel
					roles={levels.noAuthority}
					{pinRank}
					{onMove}
					last={!markerAfterNoAuthority}
				/>
				{#if markerAfterNoAuthority && authority}
					<YouAreHereMarker {authority} last />
				{/if}
			{/snippet}
		</RoleLadderSection>
	</div>
{/if}
