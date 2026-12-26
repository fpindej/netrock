<script lang="ts">
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { isFailingJob } from '#lib/utils/jobs.ts';
	import { EmptyState, PageHeader } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import * as Dialog from '#lib/components/ui/dialog';
	import { JobTable, runAdminAction } from '#lib/components/admin';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { createCooldown } from '#lib/state';
	import { hasPermission, Permissions } from '#lib/utils';
	import { RefreshCw, Loader2, SearchX } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let failingOnly = $derived(page.url.searchParams.get('outcome') === 'failing');
	let jobs = $derived(failingOnly ? data.jobs.filter(isFailingJob) : data.jobs);
	let canManageJobs = $derived(hasPermission(data.user, Permissions.Jobs.Manage));
	let isRestoring = $state(false);
	let restoreDialog = $state<HTMLElement | null>(null);
	let restoreDialogOpen = $state(false);
	const cooldown = createCooldown();

	$effect(() => {
		if (!canManageJobs) restoreDialogOpen = false;
	});

	async function restoreJobs() {
		if (!canManageJobs || isRestoring) return;
		const succeeded = await runAdminAction(() => browserClient.POST('/api/v1/admin/jobs/restore'), {
			setBusy: (busy) => (isRestoring = busy),
			getDialog: () => restoreDialog,
			cooldown,
			fallback: m.admin_jobs_restoreError()
		});
		if (!succeeded) return;
		restoreDialogOpen = false;

		toast.success(m.admin_jobs_restoreSuccess());
		await refreshAll();
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminJobs_title() })}</title>
	<meta name="description" content={m.meta_adminJobs_description()} />
</svelte:head>

<div class="workspace-canvas">
	<PageHeader title={m.admin_jobs_title()} description={m.admin_jobs_description()}>
		{#snippet actions()}
			{#if canManageJobs}
				<Dialog.Root bind:open={restoreDialogOpen}>
					<Dialog.Trigger>
						{#snippet child({ props })}
							<Button variant="outline" class="min-h-11 w-full sm:w-auto" {...props}>
								<RefreshCw class="me-2 h-4 w-4" />
								{m.admin_jobs_restore()}
							</Button>
						{/snippet}
					</Dialog.Trigger>
					<Dialog.Content bind:ref={restoreDialog}>
						<Dialog.Header>
							<Dialog.Title>{m.admin_jobs_restore()}</Dialog.Title>
							<Dialog.Description>{m.admin_jobs_restoreConfirm()}</Dialog.Description>
						</Dialog.Header>
						<Dialog.Footer class="flex-col-reverse sm:flex-row">
							<Button
								class="min-h-11"
								variant="outline"
								onclick={() => (restoreDialogOpen = false)}
							>
								{m.common_cancel()}
							</Button>
							<Button
								class="min-h-11"
								disabled={isRestoring || cooldown.active}
								onclick={restoreJobs}
							>
								{#if cooldown.active}
									{m.common_waitSeconds({ seconds: cooldown.remaining })}
								{:else}
									{#if isRestoring}
										<Loader2 class="me-2 h-4 w-4 animate-spin" />
									{/if}
									{m.admin_jobs_restore()}
								{/if}
							</Button>
						</Dialog.Footer>
					</Dialog.Content>
				</Dialog.Root>
			{/if}
		{/snippet}
	</PageHeader>

	<Card.Root>
		<Card.Content class="p-0">
			{#if failingOnly}
				<div class="flex flex-wrap items-center justify-between gap-2 border-b px-4 py-2 text-sm">
					<span class="font-medium">{m.admin_jobs_failingFilter()} ({jobs.length})</span>
					<Button variant="link" href={resolve('admin/jobs')} class="min-h-11">
						{m.admin_jobs_showAll()}
					</Button>
				</div>
			{/if}
			{#if failingOnly && !jobs.length}
				<EmptyState icon={SearchX} message={m.admin_jobs_noFailures()} />
			{:else}
				<JobTable {jobs} />
			{/if}
		</Card.Content>
	</Card.Root>
</div>
