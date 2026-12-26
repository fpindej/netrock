<script lang="ts">
	import { PageHeader } from '#lib/components/common';
	import {
		DashboardGrid,
		DashboardStats,
		createDashboardResources,
		getAccountReadiness
	} from '#lib/components/dashboard';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let user = $derived(data.user);
	let greeting = $derived(
		user.firstName ? m.dashboard_welcome({ name: user.firstName }) : m.dashboard_welcomeGeneric()
	);
	let readiness = $derived(getAccountReadiness(user));
	let summary = $derived(
		readiness.done === readiness.total
			? m.dashboard_summary_ready()
			: m.dashboard_summary_stepsLeft({ count: readiness.total - readiness.done })
	);

	// Recreated when the signed-in user reloads (their permissions may have changed), so a widget
	// never keeps data it may no longer read.
	let resources = $derived(createDashboardResources(user, () => new Date()));
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_dashboard_title() })}</title>
	<meta name="description" content={m.meta_dashboard_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={greeting} description={summary} />

	<DashboardStats {user} {resources} />

	<DashboardGrid {user} {resources} />
</div>
