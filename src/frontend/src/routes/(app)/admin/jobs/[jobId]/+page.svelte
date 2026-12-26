<script lang="ts">
	import { jobLabel } from '#lib/utils/jobs.ts';
	import { PageHeader } from '#lib/components/common';
	import { JobInfoCard, JobActionsCard, JobExecutionHistory } from '#lib/components/admin';
	import { hasPermission, Permissions } from '#lib/utils';
	import { setDynamicLabel, clearDynamicLabel } from '#lib/state/breadcrumb.svelte.ts';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let title = $derived(jobLabel(data.job.id));
	let canManageJobs = $derived(hasPermission(data.user, Permissions.Jobs.Manage));

	$effect(() => {
		setDynamicLabel(title);
		return () => clearDynamicLabel();
	});
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title })}</title>
	<meta name="description" content={m.meta_adminJobDetail_description()} />
</svelte:head>

<div class="workspace-canvas">
	<PageHeader {title}>
		{#snippet meta()}
			{#if title !== data.job.id}<p class="font-mono text-xs wrap-anywhere text-muted-foreground">
					{data.job.id}
				</p>{/if}
		{/snippet}
	</PageHeader>

	<div
		class={['grid gap-4 sm:gap-5', canManageJobs && '@min-[54rem]:grid-cols-[minmax(0,1fr)_22rem]']}
	>
		<JobInfoCard job={data.job} />
		{#if canManageJobs}
			{#key data.job.id}<JobActionsCard jobId={data.job.id} isPaused={data.job.isPaused} />{/key}
		{/if}
	</div>

	{#key data.job.id}<JobExecutionHistory executions={data.job.executionHistory} />{/key}
</div>
