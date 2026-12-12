<script lang="ts">
	import { Badge } from '$lib/components/ui/badge';
	import { MapPin } from '@lucide/svelte';
	import type { CallerRoleAuthority } from '$lib/types';
	import * as m from '$lib/paraglide/messages';
	import RoleLadderRow from './RoleLadderRow.svelte';

	interface Props {
		authority: CallerRoleAuthority;
	}

	let { authority }: Props = $props();

	let callerRank = $derived(authority.rank ?? 0);
	let body = $derived.by(() => {
		if (callerRank === 0) return m.admin_roles_youAreHereBodyRankZero();
		return authority.canManageRoles
			? m.admin_roles_youAreHereBody()
			: m.admin_roles_youAreHereBodyViewOnly();
	});
</script>

<RoleLadderRow>
	{#snippet rank()}
		<Badge class="mt-0.5 px-2 whitespace-nowrap">{m.admin_roles_you()}</Badge>
	{/snippet}

	<div
		role="note"
		class="flex items-start gap-3 rounded-xl border-2 border-primary bg-muted/60 px-4 py-3 text-sm"
	>
		<MapPin class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
		<div class="min-w-0">
			<p class="font-semibold">{m.admin_roles_youAreHere({ rank: callerRank })}</p>
			<p class="break-words text-muted-foreground">{body}</p>
		</div>
	</div>
</RoleLadderRow>
