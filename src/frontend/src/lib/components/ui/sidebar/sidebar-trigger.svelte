<script lang="ts">
	import * as m from '#lib/paraglide/messages';
	import { Button } from '#lib/components/ui/button';
	import { cn } from '#lib/utils';
	import PanelLeftIcon from '@lucide/svelte/icons/panel-left';
	import type { ComponentProps } from 'svelte';
	import { useSidebar } from './context.svelte';

	let {
		ref = $bindable(null),
		class: className,
		onclick,
		...restProps
	}: ComponentProps<typeof Button> & {
		onclick?: (e: MouseEvent) => void;
	} = $props();

	const sidebar = useSidebar();
</script>

<Button
	bind:ref
	data-sidebar="trigger"
	aria-expanded={sidebar.isMobile ? sidebar.openMobile : sidebar.open}
	data-slot="sidebar-trigger"
	variant="ghost"
	size="icon"
	class={cn('size-7', className)}
	type="button"
	onclick={(e: MouseEvent) => {
		// WebKit leaves clicked buttons unfocused. Give the sheet a return target before it opens.
		if (sidebar.isMobile && e.currentTarget instanceof HTMLElement) {
			e.currentTarget.focus({ preventScroll: true });
		}
		onclick?.(e);
		sidebar.toggle();
	}}
	{...restProps}
>
	<PanelLeftIcon />
	<span class="sr-only">{m.shortcuts_toggleSidebar()}</span>
</Button>
