<script lang="ts">
	import { onMount, tick } from 'svelte';
	import { ArrowLeft, ChevronRight, CircleAlert, Pause, Play } from '@lucide/svelte';
	import { browserClient, getErrorMessage } from '#lib/api';
	import { Button } from '#lib/components/ui/button';
	import { Badge } from '#lib/components/ui/badge';
	import {
		formatJobDate,
		getJobOutcomeLabel,
		getJobOutcomeVariant,
		getJobStatusLabel,
		jobLabel
	} from '#lib/utils/jobs.ts';
	import * as m from '#lib/paraglide/messages';
	import type { components } from '#lib/api/v1';

	type Proposal = components['schemas']['AssistantActionProposalResponse'];
	interface Props {
		verify?: () => Promise<boolean>;
		canAct: boolean;
	}
	let { verify, canAct }: Props = $props();
	let list = $state<components['schemas']['AssistantJobListResponse']>();
	let detail = $state<components['schemas']['AssistantJobDetailResponse']>();
	let proposal = $state<Proposal>();
	let busy = $state(false);
	let message = $state('');
	let failure = $state('');
	let expired = $state(false);
	let section = $state<HTMLElement>();
	const controller = new AbortController();
	const { signal } = controller;

	async function run(task: () => Promise<void>) {
		if (busy) return;
		busy = true;
		message = failure = '';
		try {
			if (verify && !(await verify())) return;
			signal.throwIfAborted();
			await task();
		} catch (error) {
			if (!signal.aborted) failure = getErrorMessage(error, m.assistant_jobs_failed());
		} finally {
			busy = false;
			await tick();
			section?.focus();
		}
	}

	// Give each read its own deadline so reloading after a timeout still works.
	function readSignal() {
		return AbortSignal.any([signal, AbortSignal.timeout(10_000)]);
	}

	async function load() {
		const { data, error } = await browserClient.GET('/api/v1/assistant/tools/jobs', {
			signal: readSignal(),
			cache: 'no-store'
		});
		if (!data) throw error;
		list = data;
		detail = undefined;
	}
	async function inspect(jobId: string) {
		const { data, error } = await browserClient.GET('/api/v1/assistant/tools/jobs/{jobId}', {
			params: { path: { jobId } },
			signal: readSignal(),
			cache: 'no-store'
		});
		if (!data) throw error;
		if (data.job.id !== jobId) throw new Error();
		detail = data;
	}
	async function propose(jobId: string, paused: boolean) {
		const operation = paused ? 'Resume' : 'Pause';
		const { data, error } = await browserClient.POST(
			'/api/v1/assistant/tools/jobs/{jobId}/proposals',
			{ params: { path: { jobId } }, body: { operation }, signal }
		);
		if (!data) throw error;
		if (data.jobId !== jobId || data.operation !== operation || data.isPaused !== paused)
			throw new Error();
		expired = false;
		proposal = data;
	}
	async function cancel(value: Proposal) {
		proposal = undefined;
		const { response, error } = await browserClient.POST('/api/v1/assistant/tools/actions/cancel', {
			body: { approvalToken: value.approvalToken },
			keepalive: true
		});
		if (!response.ok) throw error;
	}
	async function confirmAction(value: Proposal) {
		const { jobId, operation, approvalToken } = value;
		proposal = undefined;
		detail = undefined;
		list = undefined;
		if (!(Date.parse(value.expiresAt) > Date.now())) throw new Error();
		const { data, error } = await browserClient.POST('/api/v1/assistant/tools/actions/confirm', {
			body: { jobId, operation, approvalToken },
			signal
		});
		if (!data) throw error;
		message = data.isPaused ? m.admin_jobDetail_pauseSuccess() : m.admin_jobDetail_resumeSuccess();
		await load();
	}
	$effect(() => {
		const active = proposal;
		if (!active) return;
		const timer = setTimeout(
			() => (expired = true),
			Math.max(0, Date.parse(active.expiresAt) - Date.now())
		);
		return () => clearTimeout(timer);
	});
	onMount(() => {
		void run(load);
		return () => {
			controller.abort();
			if (proposal) void cancel(proposal).catch(() => {});
		};
	});
</script>

<section
	bind:this={section}
	tabindex="-1"
	aria-label={m.admin_jobs_title()}
	aria-busy={busy}
	class="min-h-0 flex-1 space-y-3 overflow-y-auto pe-1 outline-none"
>
	<p class="text-muted-foreground">{m.assistant_jobs_privacy()}</p>
	{#if message}<p role="status" class="font-medium text-primary">{message}</p>{/if}
	{#if failure}<p role="alert" class="text-destructive">{failure}</p>
		<Button variant="outline" class="min-h-11" disabled={busy} onclick={() => run(load)}>
			{m.assistant_jobs_reload()}
		</Button>
	{:else if proposal}
		{@const value = proposal}
		<div class="space-y-3 rounded-xl border bg-muted/40 p-4">
			<h3 class="flex items-center gap-2 font-semibold">
				<CircleAlert class="size-4" />{value.operation === 'Pause'
					? m.assistant_jobs_pause()
					: m.assistant_jobs_resume()}
			</h3>
			<p class="font-medium [overflow-wrap:anywhere]">{jobLabel(value.jobId)}</p>
			<code class="block text-xs [overflow-wrap:anywhere]">{value.jobId}</code>
			<p>
				{value.operation === 'Pause'
					? m.assistant_jobs_pauseImpact()
					: m.assistant_jobs_resumeImpact()}
			</p>
			<p class="text-xs text-muted-foreground" aria-live="polite">
				{expired
					? m.assistant_jobs_expired()
					: m.assistant_jobs_expiry({ date: formatJobDate(value.expiresAt) })}
			</p>
			<div class="flex flex-wrap gap-2">
				<Button
					class="min-h-11"
					variant="outline"
					disabled={busy}
					onclick={() => run(() => cancel(value))}
				>
					{m.assistant_chat_cancel()}
				</Button>
				<Button
					class="min-h-11"
					disabled={busy || expired || !canAct}
					onclick={() => run(() => confirmAction(value))}
				>
					{value.operation === 'Pause'
						? m.assistant_jobs_confirmPause()
						: m.assistant_jobs_confirmResume()}
				</Button>
			</div>
		</div>
	{:else if detail}
		{@const job = detail.job}
		<Button variant="ghost" class="min-h-11" disabled={busy} onclick={() => run(load)}>
			<ArrowLeft />{m.nav_adminJobs()}
		</Button>
		<div class="space-y-2 rounded-xl border p-4">
			<h3 class="font-semibold [overflow-wrap:anywhere]">{jobLabel(job.id)}</h3>
			<Badge variant={getJobOutcomeVariant(job.lastRunOutcome)}>
				{getJobOutcomeLabel(job.lastRunOutcome)}
			</Badge>
			{#if job.isPaused}<Badge variant="outline">{m.admin_jobs_status_paused()}</Badge>{/if}
			<p>{m.admin_jobDetail_nextExecution()} · {formatJobDate(job.nextExecution)}</p>
			<p class="text-muted-foreground">
				{m.admin_jobs_col_schedule()} · <code class="[overflow-wrap:anywhere]">{job.cron}</code>
			</p>
			{#if canAct}<Button
					class="min-h-11"
					variant="outline"
					disabled={busy}
					onclick={() => run(() => propose(job.id, job.isPaused))}
				>
					{#if job.isPaused}<Play />{m.assistant_jobs_resume()}{:else}<Pause
						/>{m.assistant_jobs_pause()}{/if}
				</Button>{/if}
		</div>
		<h3 class="font-semibold">{m.admin_jobDetail_executionHistory()}</h3>
		<ul class="divide-y">
			{#each detail.recentRuns as item, i (i)}
				<li class="flex flex-wrap justify-between gap-2 py-2">
					<span>{getJobStatusLabel(item.status)}</span><span class="text-muted-foreground">
						{formatJobDate(item.startedAt)}
					</span>
				</li>
			{:else}<li>{m.admin_jobDetail_noHistory()}</li>{/each}
		</ul>
	{:else if list}
		<ul class="divide-y">
			{#each list.jobs as job (job.id)}
				<li>
					<button
						type="button"
						class="flex min-h-14 w-full items-center gap-2 rounded-lg p-2 text-start hover:bg-muted focus-visible:ring-2 focus-visible:ring-ring"
						disabled={busy}
						onclick={() => run(() => inspect(job.id))}
					>
						<span class="min-w-0 flex-1 font-medium [overflow-wrap:anywhere]">
							{jobLabel(job.id)}
						</span>
						<Badge variant={job.isPaused ? 'outline' : getJobOutcomeVariant(job.lastRunOutcome)}>
							{job.isPaused ? m.admin_jobs_status_paused() : getJobOutcomeLabel(job.lastRunOutcome)}
						</Badge><ChevronRight class="size-4 shrink-0" />
					</button>
				</li>
			{:else}<li>{m.admin_jobs_noJobs()}</li>{/each}
		</ul>
		{#if list.truncated}<p>{m.assistant_jobs_truncated()}</p>{/if}
	{/if}
</section>
