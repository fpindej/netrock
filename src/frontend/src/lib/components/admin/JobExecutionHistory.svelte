<script lang="ts">
	import { focusPage } from '#lib/utils/navigation-focus.ts';
	import { EmptyState } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Badge } from '#lib/components/ui/badge';
	import * as Table from '#lib/components/ui/table';
	import { History } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { JobExecution } from '#lib/types';
	import {
		formatJobDate,
		formatJobDuration,
		getJobStatusLabel,
		getJobStatusVariant
	} from '#lib/utils/jobs.ts';
	import JobErrorDetails from './JobErrorDetails.svelte';

	interface Props {
		executions: JobExecution[];
	}

	let { executions }: Props = $props();

	let selected = $state<JobExecution | null>(null);
	let opener: HTMLButtonElement | null = null;
	let dialogOpen = $state(false);

	function openError(execution: JobExecution, button: HTMLButtonElement): void {
		opener = button;
		selected = execution;
		dialogOpen = true;
	}
</script>

{#snippet viewErrorButton(execution: JobExecution)}
	<Button
		variant="outline"
		class="min-h-11"
		aria-haspopup="dialog"
		aria-label={m.admin_jobDetail_viewErrorFrom({ date: formatJobDate(execution.startedAt) })}
		onclick={(event) => openError(execution, event.currentTarget as HTMLButtonElement)}
	>
		{m.admin_jobDetail_viewError()}
	</Button>
{/snippet}

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_jobDetail_executionHistory()}</Card.Title>
	</Card.Header>
	<Card.Content class="p-0">
		{#if executions.length === 0}
			<EmptyState icon={History} message={m.admin_jobDetail_noHistory()} />
		{:else}
			<!-- Mobile: card list -->
			<div class="divide-y md:hidden">
				{#each executions as execution (execution.jobId)}
					<div class="space-y-1 p-4">
						<div class="flex items-center justify-between">
							<span class="text-xs text-muted-foreground">
								{formatJobDate(execution.startedAt)}
							</span>
							<Badge variant={getJobStatusVariant(execution.status)}>
								{getJobStatusLabel(execution.status)}
							</Badge>
						</div>
						{#if execution.duration}
							<p class="text-xs text-muted-foreground">
								{m.admin_jobDetail_col_duration()}: {formatJobDuration(execution.duration)}
							</p>
						{/if}
						{#if execution.error}
							<div class="flex items-center gap-2">
								<p class="min-w-0 flex-1 truncate text-xs text-destructive">{execution.error}</p>
								{@render viewErrorButton(execution)}
							</div>
						{/if}
					</div>
				{/each}
			</div>

			<!-- Desktop: table -->
			<div class="hidden md:block">
				<Table.Root>
					<Table.Header>
						<Table.Row class="bg-muted/50">
							<Table.Head class="px-4 py-3 text-xs tracking-wide">
								{m.admin_jobDetail_col_startedAt()}
							</Table.Head>
							<Table.Head class="px-4 py-3 text-xs tracking-wide">
								{m.admin_jobDetail_col_duration()}
							</Table.Head>
							<Table.Head class="px-4 py-3 text-xs tracking-wide">
								{m.admin_jobDetail_col_status()}
							</Table.Head>
							<Table.Head class="px-4 py-3 text-xs tracking-wide">
								{m.admin_jobDetail_col_error()}
							</Table.Head>
						</Table.Row>
					</Table.Header>
					<Table.Body>
						{#each executions as execution (execution.jobId)}
							<Table.Row>
								<Table.Cell class="px-4 py-3 text-muted-foreground">
									{formatJobDate(execution.startedAt)}
								</Table.Cell>
								<Table.Cell class="px-4 py-3 text-muted-foreground tabular-nums">
									{formatJobDuration(execution.duration)}
								</Table.Cell>
								<Table.Cell class="px-4 py-3">
									<Badge variant={getJobStatusVariant(execution.status)}>
										{getJobStatusLabel(execution.status)}
									</Badge>
								</Table.Cell>
								<Table.Cell class="max-w-xs px-4 py-3 text-muted-foreground">
									{#if execution.error}
										<div class="flex items-center gap-2">
											<span class="min-w-0 flex-1 truncate">{execution.error}</span>
											{@render viewErrorButton(execution)}
										</div>
									{:else}
										-
									{/if}
								</Table.Cell>
							</Table.Row>
						{/each}
					</Table.Body>
				</Table.Root>
			</div>
		{/if}
	</Card.Content>
</Card.Root>

<Dialog.Root bind:open={dialogOpen}>
	<Dialog.Content
		class="max-h-[calc(100dvh-2rem)] overflow-y-auto"
		onCloseAutoFocus={(event) => {
			event.preventDefault();
			if (opener?.isConnected) opener.focus({ preventScroll: true });
			else focusPage();
		}}
	>
		{#if selected?.error}
			<JobErrorDetails error={selected.error} startedAt={selected.startedAt} />
		{/if}
	</Dialog.Content>
</Dialog.Root>
