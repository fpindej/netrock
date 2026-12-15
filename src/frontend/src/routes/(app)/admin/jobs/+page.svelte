<script lang="ts">
	import { PageHeader } from '#lib/components/common/index.ts';
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import { JobTable } from '#lib/components/admin/index.ts';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import { createCooldown } from '#lib/state/index.ts';
	import { hasPermission, Permissions } from '#lib/utils/index.ts';
	import { RefreshCw, Loader2 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let canManageJobs = $derived(hasPermission(data.user, Permissions.Jobs.Manage));
	let isRestoring = $state(false);
	let restoreDialogOpen = $state(false);
	const cooldown = createCooldown();

	async function restoreJobs() {
		isRestoring = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/jobs/restore');
		isRestoring = false;
		restoreDialogOpen = false;

		if (response.ok) {
			toast.success(m.admin_jobs_restoreSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_jobs_restoreError()
			});
		}
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminJobs_title() })}</title>
	<meta name="description" content={m.meta_adminJobs_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.admin_jobs_title()} description={m.admin_jobs_description()}>
		{#snippet actions()}
			{#if canManageJobs}
				<Dialog.Root bind:open={restoreDialogOpen}>
					<Dialog.Trigger>
						{#snippet child({ props })}
							<Button variant="outline" class="w-full sm:w-auto" {...props}>
								<RefreshCw class="me-2 h-4 w-4" />
								{m.admin_jobs_restore()}
							</Button>
						{/snippet}
					</Dialog.Trigger>
					<Dialog.Content>
						<Dialog.Header>
							<Dialog.Title>{m.admin_jobs_restore()}</Dialog.Title>
							<Dialog.Description>{m.admin_jobs_restoreConfirm()}</Dialog.Description>
						</Dialog.Header>
						<Dialog.Footer class="flex-col-reverse sm:flex-row">
							<Button variant="outline" onclick={() => (restoreDialogOpen = false)}>
								{m.common_cancel()}
							</Button>
							<Button disabled={isRestoring || cooldown.active} onclick={restoreJobs}>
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
			<JobTable jobs={data.jobs} />
		</Card.Content>
	</Card.Root>
</div>
