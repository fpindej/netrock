<script lang="ts">
	import { EmptyState } from '$lib/components/common';
	import { Shield } from '@lucide/svelte';
	import type { AdminRole, CallerRoleAuthority } from '$lib/types';
	import {
		getCallerPinRank,
		getHighestCustomRank,
		getYouAreHerePlacement,
		splitRolesByScope
	} from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
	import RankZeroSlot from './RankZeroSlot.svelte';
	import RoleLadderSection from './RoleLadderSection.svelte';
	import RoleScopeBoundary from './RoleScopeBoundary.svelte';

	interface Props {
		/** The roles list, in the server's order (rank descending, then name). */
		roles: AdminRole[];
		/**
		 * The caller authority, or null when it did not load: then there is no marker and only
		 * the highest held roles get the "Your rank" pin.
		 */
		authority: CallerRoleAuthority | null;
	}

	let { roles, authority }: Props = $props();

	let sections = $derived(splitRolesByScope(roles));
	let placement = $derived(
		authority ? getYouAreHerePlacement(sections, authority.rank ?? 0) : undefined
	);
	let pinRank = $derived(getCallerPinRank(roles, authority));
	let highestCustomRank = $derived(getHighestCustomRank(authority?.tenantRankCeiling));
	let hasPlatform = $derived(sections.platform.length > 0);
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
				roles={sections.platform}
				showRankLabel
				markerAuthority={placement?.section === 'platform' ? (authority ?? undefined) : undefined}
				markerIndex={placement?.index}
				{pinRank}
			/>
			<RoleScopeBoundary />
		{/if}
		<RoleLadderSection
			title={m.admin_roles_tenantScope()}
			hint={highestCustomRank === null
				? m.admin_roles_tenantScopeHintNoCeiling()
				: m.admin_roles_tenantScopeHint({ max: highestCustomRank })}
			listLabel={m.admin_roles_tenantLadderLabel()}
			roles={sections.tenant}
			showRankLabel={!hasPlatform}
			markerAuthority={placement?.section === 'tenant' ? (authority ?? undefined) : undefined}
			markerIndex={placement?.index}
			{pinRank}
		>
			{#snippet footer()}
				<RankZeroSlot />
			{/snippet}
		</RoleLadderSection>
	</div>
{/if}
