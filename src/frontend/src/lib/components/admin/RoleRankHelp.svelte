<script lang="ts">
	import * as m from '$lib/paraglide/messages';

	interface Props {
		/** The element id, referenced by the rank input's `aria-describedby`. */
		id: string;
		/** The built-in tenant ranks from `formatBuiltInTenantRoleRanks`; left out when empty. */
		builtInRanks: string;
	}

	let { id, builtInRanks }: Props = $props();
</script>

<p {id} class="mt-1 text-xs text-muted-foreground">
	{m.admin_roles_rankHelp()}
	{#if builtInRanks}
		{m.admin_roles_rankBuiltIn({ roles: builtInRanks })}
	{/if}
</p>
