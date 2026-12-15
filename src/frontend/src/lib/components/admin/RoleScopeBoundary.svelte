<script lang="ts">
	import { Shield } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import RoleLadderRow from './RoleLadderRow.svelte';
</script>

<RoleLadderRow element="div">
	<p
		class="flex items-center gap-2 pt-3 pb-2 text-xs font-semibold text-muted-foreground sm:text-sm"
	>
		<span class="h-px min-w-4 flex-1 border-t border-dashed" aria-hidden="true"></span>
		<Shield class="size-3.5 shrink-0" aria-hidden="true" />
		<span class="min-w-0 text-center break-words">{m.admin_roles_scopeBoundary()}</span>
		<span class="h-px min-w-4 flex-1 border-t border-dashed" aria-hidden="true"></span>
	</p>
</RoleLadderRow>
