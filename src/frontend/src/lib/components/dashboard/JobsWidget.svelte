<script lang="ts">
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import { Badge } from '#lib/components/ui/badge';
	import { CircleAlert, CircleCheck } from '@lucide/svelte';
	import { formatJobDate, getJobStatusLabel, getJobStatusVariant } from '#lib/utils/jobs.ts';
	import * as m from '#lib/paraglide/messages';
	import DashboardWidget from './DashboardWidget.svelte';
	import { getFailedJobs, sortJobsForTriage } from './resources';
	import type { DashboardWidgetProps } from './widgets';

	/** Jobs listed; the summary line counts every job. */
	const JOB_ROWS = 5;

	let { resources }: DashboardWidgetProps = $props();

	let jobs = $derived(resources.jobs);
	let all = $derived(jobs.data ?? []);
	let failedCount = $derived(getFailedJobs(all).length);
	let rows = $derived(sortJobsForTriage(all).slice(0, JOB_ROWS));

	$effect(() => {
		jobs.ensure();
	});
</script>

<DashboardWidget
	title={m.dashboard_jobs_title()}
	href={resolve(adminRoutes.jobs.path)}
	status={jobs.status}
	emptyMessage={m.dashboard_jobs_empty()}
	onRetry={jobs.load}
>
	<div class="mb-3 flex items-start gap-2">
		{#if failedCount > 0}
			<CircleAlert aria-hidden="true" class="mt-0.5 size-4 shrink-0 text-destructive" />
			<p class="min-w-0 text-sm font-medium">
				{m.dashboard_jobs_summaryFailed({ count: failedCount })}
			</p>
		{:else}
			<CircleCheck aria-hidden="true" class="mt-0.5 size-4 shrink-0 text-success" />
			<p class="min-w-0 text-sm font-medium">
				{m.dashboard_jobs_summaryHealthy({ count: all.length })}
			</p>
		{/if}
	</div>
	<ul class="divide-y">
		{#each rows as job (job.id)}
			<li>
				<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
				<a
					href={resolve(`admin/jobs/${job.id}`)}
					class="-mx-2 flex min-h-11 items-center gap-3 rounded-md px-2 py-2 hover:bg-muted/40 focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
				>
					<span class="min-w-0 flex-1">
						<span class="block truncate text-sm font-medium">{job.id}</span>
						<span class="block truncate text-xs text-muted-foreground">
							{job.lastExecution
								? m.dashboard_jobs_lastRun({ date: formatJobDate(job.lastExecution) })
								: m.dashboard_jobs_neverRun()}
						</span>
					</span>
					<Badge variant={getJobStatusVariant(job.lastStatus, job.isPaused)} class="shrink-0">
						{getJobStatusLabel(job.lastStatus, job.isPaused)}
					</Badge>
				</a>
				<!-- eslint-enable svelte/no-navigation-without-resolve -->
			</li>
		{/each}
	</ul>
</DashboardWidget>
