<script lang="ts">
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import * as m from '#lib/paraglide/messages';
	import DashboardWidget from './DashboardWidget.svelte';
	import EventList from './EventList.svelte';
	import type { DashboardWidgetProps } from './widgets';

	let { resources }: DashboardWidgetProps = $props();

	let activity = $derived(resources.myActivity);

	$effect(() => {
		activity.ensure();
	});
</script>

<DashboardWidget
	title={m.dashboard_activity_title()}
	href={resolve(routes.settings)}
	status={activity.status}
	emptyMessage={m.dashboard_activity_empty()}
	onRetry={activity.load}
>
	<EventList events={activity.data?.items ?? []} />
</DashboardWidget>
