<script lang="ts">
	import { EmptyState } from '#lib/components/common';
	import { Badge } from '#lib/components/ui/badge';
	import * as Table from '#lib/components/ui/table';
	import { Clock } from '@lucide/svelte';
	import { resolve } from '$app/paths';
	import * as m from '#lib/paraglide/messages';
	import type { Job } from '#lib/types';
	import {
		jobLabel,
		formatJobDate,
		getJobStatusLabel,
		getJobStatusVariant
	} from '#lib/utils/jobs.ts';

	interface Props {
		jobs: Job[];
	}

	let { jobs }: Props = $props();

	function formatDate(date: string | null | undefined): string {
		return formatJobDate(date, m.admin_jobs_never());
	}
</script>

{#snippet name(id: string)}
	{@const label = jobLabel(id)}
	<span class="block text-sm font-medium wrap-anywhere">{label}</span>
	{#if id !== label}<code class="mt-1 block text-xs wrap-anywhere text-muted-foreground">
			{id}
		</code>{/if}
{/snippet}
{#snippet next(job: Job)}
	{job.isPaused ? m.admin_jobs_status_paused() : formatDate(job.nextExecution)}
{/snippet}

{#if jobs.length === 0}
	<EmptyState icon={Clock} message={m.admin_jobs_noJobs()} />
{:else}
	<!-- Mobile: card list -->
	<div class="divide-y @min-[64rem]:hidden">
		{#each jobs as job (job.id)}
			<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
			<a
				href={resolve(`admin/jobs/${job.id}`)}
				class="block p-4 transition-colors hover:bg-muted/50"
			>
				<div class="mb-3 flex items-start justify-between gap-2">
					<div class="min-w-0">{@render name(job.id)}</div>
					<Badge variant={getJobStatusVariant(job.lastStatus, job.isPaused)}>
						{getJobStatusLabel(job.lastStatus, job.isPaused)}
					</Badge>
				</div>
				<div class="grid gap-1 text-xs text-muted-foreground tabular-nums">
					<span>{m.admin_jobs_col_schedule()}: {job.cron}</span>
					<span>{m.admin_jobs_col_lastRun()}: {formatDate(job.lastExecution)}</span>
					<span>{m.admin_jobs_col_nextRun()}: {@render next(job)}</span>
				</div>
			</a>
		{/each}
	</div>

	<!-- Desktop: table -->
	<div class="hidden @min-[64rem]:block">
		<Table.Root>
			<Table.Header>
				<Table.Row class="bg-muted/50">
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						{m.admin_jobs_col_name()}
					</Table.Head>
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						{m.admin_jobs_col_schedule()}
					</Table.Head>
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						{m.admin_jobs_col_lastRun()}
					</Table.Head>
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						{m.admin_jobs_col_nextRun()}
					</Table.Head>
					<Table.Head class="px-4 py-3 text-end text-xs tracking-wide">
						{m.admin_jobs_col_status()}
					</Table.Head>
				</Table.Row>
			</Table.Header>
			<Table.Body>
				{#each jobs as job (job.id)}
					<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
					<Table.Row class="relative focus-within:bg-muted/50">
						<Table.Cell class="px-4 py-4 whitespace-normal">
							<a
								href={resolve(`admin/jobs/${job.id}`)}
								class="after:absolute after:inset-0 hover:underline"
							>
								{@render name(job.id)}
							</a>
						</Table.Cell>
						<Table.Cell
							class="px-4 py-3 font-mono text-xs wrap-anywhere whitespace-normal text-muted-foreground"
						>
							{job.cron}
						</Table.Cell>
						<Table.Cell class="px-4 py-3 whitespace-normal text-muted-foreground tabular-nums">
							{formatDate(job.lastExecution)}
						</Table.Cell>
						<Table.Cell class="px-4 py-3 whitespace-normal text-muted-foreground tabular-nums">
							{@render next(job)}
						</Table.Cell>
						<Table.Cell class="px-4 py-3 text-end">
							<Badge variant={getJobStatusVariant(job.lastStatus, job.isPaused)}>
								{getJobStatusLabel(job.lastStatus, job.isPaused)}
							</Badge>
						</Table.Cell>
					</Table.Row>
				{/each}
			</Table.Body>
		</Table.Root>
	</div>
{/if}
