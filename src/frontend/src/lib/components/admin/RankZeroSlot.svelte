<script lang="ts">
	import * as m from '$lib/paraglide/messages';
	import RoleLadderRow from './RoleLadderRow.svelte';
</script>

<!-- The bottom of the ladder: where every new custom role starts. Always the last row. -->
<RoleLadderRow rail="end" class="pb-0">
	{#snippet rank()}
		<span class="text-base leading-6 font-semibold break-all tabular-nums sm:text-2xl">
			<span class="sr-only">{m.admin_roles_rank()}</span>
			0
		</span>
	{/snippet}
	{#snippet node()}
		<span class="size-6 rounded-full border-2 border-dashed bg-background"></span>
	{/snippet}

	<p class="rounded-xl border border-dashed px-4 py-3 text-sm break-words text-muted-foreground">
		<span class="font-semibold text-foreground">{m.admin_roles_rankZeroTitle()}</span>
		{m.admin_roles_rankZeroBody()}
	</p>
</RoleLadderRow>
