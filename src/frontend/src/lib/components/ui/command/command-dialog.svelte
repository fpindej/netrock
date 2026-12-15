<script lang="ts">
	import type { Command as CommandPrimitive, Dialog as DialogPrimitive } from 'bits-ui';
	import type { Snippet } from 'svelte';
	import Command from './command.svelte';
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import type { WithoutChildrenOrChild } from '#lib/utils/index.ts';

	let {
		open = $bindable(false),
		ref = $bindable(null),
		value = $bindable(''),
		title,
		description,
		portalProps,
		children,
		...restProps
	}: WithoutChildrenOrChild<DialogPrimitive.RootProps> &
		WithoutChildrenOrChild<CommandPrimitive.RootProps> & {
			portalProps?: DialogPrimitive.PortalProps;
			children: Snippet;
			title: string;
			description: string;
		} = $props();

	$effect(() => {
		if (open) value = '';
	});
</script>

<Dialog.Root bind:open {...restProps}>
	<!-- Project divergence from shadcn: the 44px dialog close button sits in the 48px search
	     row (top-0.5 centres it there) and the row reserves its width (pe-13), so a tap at the
	     end of the query reaches the input. At 2px from the clipped top edge an outer focus ring
	     would lose its top, so the ring is drawn inset here. command.test.ts pins it; re-apply
	     after regenerating. -->
	<Dialog.Content
		class="overflow-hidden p-0 **:data-dialog-close:top-0.5 **:data-dialog-close:ring-offset-0 **:data-dialog-close:focus-visible:ring-inset"
		{portalProps}
	>
		<Dialog.Header class="sr-only">
			<Dialog.Title>{title}</Dialog.Title>
			<Dialog.Description>{description}</Dialog.Description>
		</Dialog.Header>
		<Command
			class="**:data-[slot=command-input-wrapper]:h-12 **:data-[slot=command-input-wrapper]:pe-13 [&_[data-command-group]]:px-2 [&_[data-command-group]:not([hidden])_~[data-command-group]]:pt-0 [&_[data-command-input-wrapper]_svg]:size-5 [&_[data-command-input]]:h-12 [&_[data-command-item]]:px-2 [&_[data-command-item]]:py-3 [&_[data-command-item]_svg]:size-5"
			{...restProps}
			bind:value
			bind:ref
			{children}
		/>
	</Dialog.Content>
</Dialog.Root>
