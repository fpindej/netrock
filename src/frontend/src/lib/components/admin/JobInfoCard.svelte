<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import { Activity, Calendar, History, Code } from '@lucide/svelte';
	import { InfoItem } from '#lib/components/profile';
	import * as m from '#lib/paraglide/messages';
	import type { JobDetail } from '#lib/types';
	import { formatJobDate } from '#lib/utils/jobs.ts';
	import JobOutcomeBadges from './JobOutcomeBadges.svelte';

	interface Props {
		job: JobDetail;
	}

	let { job }: Props = $props();

	function formatDate(date: string | null | undefined): string {
		return formatJobDate(date, m.admin_jobs_never());
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_jobDetail_info()}</Card.Title>
		<Card.Description>{m.admin_jobDetail_infoDescription()}</Card.Description>
	</Card.Header>
	<Card.Content class="grid gap-4 sm:grid-cols-2">
		<InfoItem icon={Code} label={m.admin_jobDetail_cronExpression()}>
			<code class="text-xs">{job.cron}</code>
		</InfoItem>

		<InfoItem icon={Activity} label={m.admin_jobDetail_lastResult()}>
			<JobOutcomeBadges {job} />
			{#if job.nextRetryAt}
				<p class="mt-1 text-xs break-normal">
					{m.admin_jobDetail_nextRetry({ date: formatJobDate(job.nextRetryAt) })}
				</p>
			{/if}
		</InfoItem>

		<InfoItem icon={History} label={m.admin_jobDetail_lastExecution()}>
			{formatDate(job.lastExecution)}
		</InfoItem>

		<InfoItem icon={Calendar} label={m.admin_jobDetail_nextExecution()}>
			{#if job.isPaused}
				<span class="text-muted-foreground">{m.admin_jobs_status_paused()}</span>
			{:else}
				{formatDate(job.nextExecution)}
			{/if}
		</InfoItem>
	</Card.Content>
</Card.Root>
