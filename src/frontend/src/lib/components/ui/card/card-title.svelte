<script lang="ts">
	import type { WithElementRef } from 'bits-ui';
	import type { HTMLAttributes } from 'svelte/elements';
	import { cn } from '#lib/utils';

	let {
		class: className,
		ref = $bindable(null),
		children,
		...restProps
	}: WithElementRef<HTMLAttributes<HTMLHeadingElement>> = $props();
</script>

<!-- NETrock page sections follow the page h1. -->
<h2
	bind:this={ref}
	class={cn('text-base leading-tight font-semibold tracking-tight', className)}
	{...restProps}
>
	{@render children?.()}
</h2>
