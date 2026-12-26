<script lang="ts">
	import type { Palette } from '#lib/config/palettes.ts';

	interface Props {
		id: Palette;
	}

	let { id }: Props = $props();
</script>

<!-- Scope only the miniature so the selection ring always uses the active palette. -->
<span
	data-palette={id}
	aria-hidden="true"
	class="flex h-12 w-16 shrink-0 overflow-hidden rounded-md border border-border bg-background @lg:h-24 @lg:w-full"
>
	<!-- Mirrors the app sidebar: canvas background behind a hairline, the current item as a
	     --sidebar-accent tint. -->
	<span class="flex w-1/4 flex-col gap-1 border-e border-border bg-sidebar p-1 @lg:gap-2 @lg:p-2">
		<span class="h-1.5 w-1/2 rounded-sm bg-primary @lg:h-2"></span>
		<span class="flex h-1.5 overflow-hidden rounded-sm bg-sidebar-accent @lg:h-3">
			<span class="ms-0.5 size-1 self-center rounded-full bg-primary @lg:ms-1 @lg:size-1.5"></span>
		</span>
		<span class="h-1 rounded-sm bg-muted-foreground/30"></span>
	</span>
	<span class="flex flex-1 flex-col gap-1 p-1.5 @lg:gap-2 @lg:p-3">
		<span class="flex items-center justify-between">
			<span class="h-1 w-2/5 rounded-sm bg-foreground @lg:h-1.5"></span>
			<span class="h-1.5 w-1/3 rounded-sm bg-primary @lg:h-3"></span>
		</span>
		<span
			class="flex flex-1 flex-col justify-evenly rounded-sm border border-border bg-card px-1 @lg:px-2"
		>
			{#each [1, 2] as row (row)}
				<span class="flex items-center gap-1.5">
					<span class="size-1 rounded-full bg-primary/70 @lg:size-2"></span>
					<span class="h-1 w-1/2 rounded-full bg-muted-foreground/40"></span>
				</span>
			{/each}
		</span>
	</span>
</span>
