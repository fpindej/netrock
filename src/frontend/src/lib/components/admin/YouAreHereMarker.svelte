<script lang="ts">
	import { MapPin } from '@lucide/svelte';
	import type { CallerRoleAuthority } from '#lib/types/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import RoleLadderRow from './RoleLadderRow.svelte';

	interface Props {
		authority: CallerRoleAuthority;
		/** Whether this is the last row, so the rail ends here. */
		last?: boolean;
	}

	let { authority, last = false }: Props = $props();

	let body = $derived.by(() => {
		if (authority.rank <= 0) return m.admin_roles_youAreHereBodyNoAuthority();
		return authority.canManageRoles
			? m.admin_roles_youAreHereBody()
			: m.admin_roles_youAreHereBodyViewOnly();
	});
</script>

<RoleLadderRow rail={last ? 'end' : 'full'} class={last ? 'pt-4 pb-0' : undefined}>
	<div
		role="note"
		class="flex items-start gap-3 rounded-xl border-2 border-primary bg-muted/60 px-4 py-3 text-sm"
	>
		<MapPin class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
		<p class="min-w-0 break-words">
			<span class="font-semibold">{m.admin_roles_youAreHere()}</span>
			<span class="text-muted-foreground">{body}</span>
		</p>
	</div>
</RoleLadderRow>
