<script lang="ts">
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import * as m from '#lib/paraglide/messages';
	import DashboardWidget from './DashboardWidget.svelte';
	import EventList from './EventList.svelte';
	import type { DashboardWidgetProps } from './widgets';

	let { resources }: DashboardWidgetProps = $props();

	let audit = $derived(resources.recentAudit);

	$effect(() => {
		audit.ensure();
	});
</script>

<DashboardWidget
	title={m.dashboard_audit_title()}
	href={resolve(adminRoutes.audit.path)}
	status={audit.status}
	emptyMessage={m.dashboard_audit_empty()}
	onRetry={audit.load}
>
	<EventList events={audit.data?.items ?? []} />
</DashboardWidget>
