<script lang="ts">
	import { Badge } from '#lib/components/ui/badge';
	import * as m from '#lib/paraglide/messages';
	import type { Job } from '#lib/types';
	import { cn } from '#lib/utils';
	import { getJobOutcomeLabel, getJobOutcomeVariant } from '#lib/utils/jobs.ts';

	interface Props {
		job: Pick<Job, 'isPaused' | 'lastRunOutcome'>;
		class?: string;
	}

	let { job, class: className }: Props = $props();
</script>

<!-- A pause does not hide how the last run went, so the two are separate badges -->
<div class={cn('flex shrink-0 flex-wrap items-center gap-1', className)}>
	{#if job.isPaused}
		<Badge variant="outline">{m.admin_jobs_status_paused()}</Badge>
	{/if}
	<Badge variant={getJobOutcomeVariant(job.lastRunOutcome)}>
		{getJobOutcomeLabel(job.lastRunOutcome)}
	</Badge>
</div>
