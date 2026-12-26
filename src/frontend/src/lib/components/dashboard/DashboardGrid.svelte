<script lang="ts">
	import { cn } from '#lib/utils';
	import type { User } from '#lib/types';
	import type { DashboardResources } from './resources';
	import { getVisibleWidgets } from './widgets';

	interface Props {
		user: User;
		resources: DashboardResources;
	}

	let { user, resources }: Props = $props();

	let widgets = $derived(getVisibleWidgets(user));
	// Four columns on wide screens; three when the widgets fill rows of three exactly (a member's
	// Home), so no row ends in an empty slot.
	let totalSpan = $derived(widgets.reduce((sum, widget) => sum + widget.span, 0));
	let threeColumns = $derived(totalSpan % 3 === 0 && totalSpan % 4 !== 0);
	// On two columns an odd total leaves one slot free; the last one-column widget fills it.
	let stretchedId = $derived(
		totalSpan % 2 === 1 ? widgets.findLast((widget) => widget.span === 1)?.id : undefined
	);
</script>

<div
	class={cn(
		'grid grid-flow-row-dense gap-2 sm:gap-3 md:grid-cols-2 lg:gap-4',
		threeColumns ? 'xl:grid-cols-3' : 'xl:grid-cols-4'
	)}
>
	{#each widgets as widget (widget.id)}
		<div
			class={cn(
				'min-w-0',
				widget.span === 2 && 'md:col-span-2',
				widget.id === stretchedId && 'md:col-span-2 xl:col-span-1'
			)}
			data-widget={widget.id}
		>
			<widget.component {user} {resources} />
		</div>
	{/each}
</div>
