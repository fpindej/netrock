<script lang="ts">
	import * as m from '#lib/paraglide/messages';
	import * as Sheet from '#lib/components/ui/sheet';
	import { cn, type WithElementRef } from '#lib/utils';
	import type { HTMLAttributes } from 'svelte/elements';
	import { SIDEBAR_WIDTH_MOBILE } from './constants';
	import { useSidebar } from './context.svelte';

	let {
		ref = $bindable(null),
		side = 'left',
		variant = 'sidebar',
		collapsible = 'offcanvas',
		class: className,
		children,
		...restProps
	}: WithElementRef<HTMLAttributes<HTMLDivElement>> & {
		side?: 'left' | 'right';
		variant?: 'sidebar' | 'floating' | 'inset';
		collapsible?: 'offcanvas' | 'icon' | 'none';
	} = $props();

	const sidebar = useSidebar();
</script>

{#if collapsible === 'none'}
	<div
		class={cn(
			'flex h-full w-(--sidebar-width) flex-col bg-sidebar text-sidebar-foreground',
			className
		)}
		bind:this={ref}
		{...restProps}
	>
		{@render children?.()}
	</div>
{:else if sidebar.isMobile}
	<Sheet.Root bind:open={() => sidebar.openMobile, (v) => sidebar.setOpenMobile(v)} {...restProps}>
		<Sheet.Content
			data-sidebar="sidebar"
			data-slot="sidebar"
			data-mobile="true"
			class="w-(--sidebar-width) bg-sidebar p-0 text-sidebar-foreground [&>button]:hidden"
			style="--sidebar-width: {SIDEBAR_WIDTH_MOBILE};"
			onCloseAutoFocus={sidebar.handleMobileCloseAutoFocus}
			{side}
		>
			<!-- Project divergence: onCloseAutoFocus runs closeMobileThen callbacks (context.svelte.ts). -->
			<Sheet.Header class="sr-only">
				<Sheet.Title>{m.commandPalette_navigation()}</Sheet.Title>
				<Sheet.Description>{m.nav_sidebarDescription()}</Sheet.Description>
			</Sheet.Header>
			<div class="flex h-full w-full flex-col">
				{@render children?.()}
			</div>
		</Sheet.Content>
	</Sheet.Root>
{:else}
	<!--
		Project divergences from upstream:
		- On a coarse pointer the icon rail widens from 3rem to 3.75rem (44px menu
		  button + 2 x 8px group padding), so the touch-sized buttons from
		  sidebar-menu-button.svelte fit without clipping.
		- The non-floating sidebar pads its outer edge by the safe-area inset
		  (viewport-fit=cover, e.g. a notched phone in landscape) and, in icon
		  mode, adds that inset to the rail width of both the gap and the
		  container, so the inset never eats into the room the icons need.
	-->
	<div
		bind:this={ref}
		class="group peer hidden text-sidebar-foreground md:block pointer-coarse:[--sidebar-width-icon:3.75rem]"
		data-state={sidebar.state}
		data-collapsible={sidebar.state === 'collapsed' ? collapsible : ''}
		data-variant={variant}
		data-side={side}
		data-slot="sidebar"
	>
		<!-- This is what handles the sidebar gap on desktop -->
		<div
			data-slot="sidebar-gap"
			class={cn(
				'relative w-(--sidebar-width) bg-transparent transition-[width] duration-200 ease-linear',
				'group-data-[collapsible=offcanvas]:w-0',
				'group-data-[side=right]:rotate-180',
				variant === 'floating' || variant === 'inset'
					? 'group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+(--spacing(4))+2px)]'
					: side === 'left'
						? 'group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+env(safe-area-inset-left,0px))]'
						: 'group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+env(safe-area-inset-right,0px))]'
			)}
		></div>
		<div
			data-slot="sidebar-container"
			role="navigation"
			aria-label={m.commandPalette_navigation()}
			class={cn(
				'fixed inset-y-0 z-10 hidden h-svh w-(--sidebar-width) transition-[inset-inline-start,inset-inline-end,width] duration-200 ease-linear md:flex',
				side === 'left'
					? 'start-0 group-data-[collapsible=offcanvas]:start-[calc(var(--sidebar-width)*-1)]'
					: 'end-0 group-data-[collapsible=offcanvas]:end-[calc(var(--sidebar-width)*-1)]',
				// Adjust the padding for floating and inset variants.
				variant === 'floating' || variant === 'inset'
					? 'p-2 group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+(--spacing(4))+2px)]'
					: cn(
							'group-data-[side=left]:border-e group-data-[side=right]:border-s',
							side === 'left'
								? 'ps-[env(safe-area-inset-left,0px)] group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+env(safe-area-inset-left,0px))]'
								: 'pe-[env(safe-area-inset-right,0px)] group-data-[collapsible=icon]:w-[calc(var(--sidebar-width-icon)+env(safe-area-inset-right,0px))]'
						),
				className
			)}
			{...restProps}
		>
			<div
				data-sidebar="sidebar"
				data-slot="sidebar-inner"
				class="flex h-full w-full flex-col bg-sidebar group-data-[variant=floating]:rounded-lg group-data-[variant=floating]:border group-data-[variant=floating]:border-sidebar-border group-data-[variant=floating]:shadow-sm"
			>
				{@render children?.()}
			</div>
		</div>
	</div>
{/if}
