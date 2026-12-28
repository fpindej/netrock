<script lang="ts" module>
	import { tv, type VariantProps } from 'tailwind-variants';
	export const sheetVariants = tv({
		base: 'bg-background fixed z-50 flex flex-col gap-4 shadow-lg panel-motion',
		variants: {
			side: {
				top: 'data-[state=closed]:slide-out-to-top-[100%] data-[state=open]:slide-in-from-top-[100%] inset-x-0 top-0 h-auto border-b',
				bottom:
					'data-[state=closed]:slide-out-to-bottom-[100%] data-[state=open]:slide-in-from-bottom-[100%] inset-x-0 bottom-0 h-auto border-t',
				left: 'data-[state=closed]:slide-out-to-left-[100%] data-[state=open]:slide-in-from-left-[100%] rtl:data-[state=closed]:slide-out-to-right-[100%] rtl:data-[state=open]:slide-in-from-right-[100%] inset-y-0 start-0 h-full w-3/4 border-e sm:max-w-sm',
				right:
					'data-[state=closed]:slide-out-to-right-[100%] data-[state=open]:slide-in-from-right-[100%] rtl:data-[state=closed]:slide-out-to-left-[100%] rtl:data-[state=open]:slide-in-from-left-[100%] inset-y-0 end-0 h-full w-3/4 border-s sm:max-w-sm'
			}
		},
		defaultVariants: {
			side: 'right'
		}
	});

	export type Side = VariantProps<typeof sheetVariants>['side'];
</script>

<script lang="ts">
	import { Dialog as SheetPrimitive } from 'bits-ui';
	import XIcon from '@lucide/svelte/icons/x';
	import type { Snippet } from 'svelte';
	import SheetPortal from './sheet-portal.svelte';
	import SheetOverlay from './sheet-overlay.svelte';
	import { cn, type WithoutChildrenOrChild } from '#lib/utils';
	import type { ComponentProps } from 'svelte';

	let {
		ref = $bindable(null),
		class: className,
		side = 'right',
		portalProps,
		children,
		...restProps
	}: WithoutChildrenOrChild<SheetPrimitive.ContentProps> & {
		portalProps?: WithoutChildrenOrChild<ComponentProps<typeof SheetPortal>>;
		side?: Side;
		children: Snippet;
	} = $props();
</script>

<SheetPortal {...portalProps}>
	<SheetOverlay />
	<SheetPrimitive.Content
		bind:ref
		data-slot="sheet-content"
		class={cn(sheetVariants({ side }), className)}
		{...restProps}
	>
		{@render children?.()}
		<!-- Project divergence from shadcn: a 44px touch target (size-11, icon centred), anchored
		     2px in (end-0.5 top-0.5) so the icon centre stays where the bare 16px icon put it.
		     sheet.test.ts pins it; re-apply after regenerating. -->
		<SheetPrimitive.Close
			class="absolute end-0.5 top-0.5 flex size-11 items-center justify-center rounded-xs opacity-70 ring-offset-background transition-opacity hover:opacity-100 focus-visible:ring-2 focus-visible:ring-ring focus-visible:ring-offset-2 focus-visible:outline-hidden disabled:pointer-events-none"
		>
			<XIcon class="size-4" />
			<span class="sr-only">Close</span>
		</SheetPrimitive.Close>
	</SheetPrimitive.Content>
</SheetPortal>
