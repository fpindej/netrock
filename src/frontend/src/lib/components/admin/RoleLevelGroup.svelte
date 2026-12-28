<script lang="ts" generics="T extends { id: string }">
	import type { Snippet } from 'svelte';
	import { Equal } from '@lucide/svelte';

	interface Props {
		/** The roles of one level (equal rank), in list order. */
		roles: T[];
		/** Renders one role card. */
		item: Snippet<[T]>;
		/** The line under tied roles, saying they share a level. */
		tieNote: string;
	}

	let { roles, item, tieNote }: Props = $props();
</script>

{#if roles.length > 1}
	<!-- Roles on one level share a dashed group: order among them does not exist. -->
	<div class="@container rounded-xl border border-dashed p-2 sm:p-3">
		<ul class="grid gap-2 sm:gap-3 @2xl:grid-cols-2">
			{#each roles as role (role.id)}
				<li class="min-w-0">{@render item(role)}</li>
			{/each}
		</ul>
		<p class="mt-2 flex items-center gap-1.5 px-1 text-xs text-muted-foreground">
			<Equal class="size-3.5 shrink-0" aria-hidden="true" />
			{tieNote}
		</p>
	</div>
{:else}
	{#each roles as role (role.id)}
		{@render item(role)}
	{/each}
{/if}
