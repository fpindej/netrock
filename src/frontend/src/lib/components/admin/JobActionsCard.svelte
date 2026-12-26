<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import * as Dialog from '#lib/components/ui/dialog';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import { createCooldown } from '#lib/state';
	import { Play, Pause, RotateCcw, Trash2, Loader2 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { runAdminAction } from './admin-action';

	interface Props {
		jobId: string;
		isPaused: boolean;
	}

	let { jobId, isPaused }: Props = $props();

	let isTriggering = $state(false);
	let isPausing = $state(false);
	let isResuming = $state(false);
	let isDeleting = $state(false);
	let triggerDialogOpen = $state(false);
	let triggerDialog = $state<HTMLElement | null>(null);
	let deleteDialogOpen = $state(false);
	let deleteDialog = $state<HTMLElement | null>(null);
	const cooldown = createCooldown();

	async function triggerJob() {
		const succeeded = await runAdminAction(
			() =>
				browserClient.POST('/api/v1/admin/jobs/{jobId}/trigger', { params: { path: { jobId } } }),
			{
				setBusy: (busy) => (isTriggering = busy),
				getDialog: () => triggerDialog,
				cooldown,
				fallback: m.admin_jobDetail_triggerError()
			}
		);
		if (!succeeded) return;

		triggerDialogOpen = false;
		toast.success(m.admin_jobDetail_triggerSuccess());
		await refreshAll();
	}

	async function pauseJob() {
		const succeeded = await runAdminAction(
			() => browserClient.POST('/api/v1/admin/jobs/{jobId}/pause', { params: { path: { jobId } } }),
			{
				setBusy: (busy) => (isPausing = busy),
				cooldown,
				fallback: m.admin_jobDetail_pauseError()
			}
		);
		if (!succeeded) return;

		toast.success(m.admin_jobDetail_pauseSuccess());
		await refreshAll();
	}

	async function resumeJob() {
		const succeeded = await runAdminAction(
			() =>
				browserClient.POST('/api/v1/admin/jobs/{jobId}/resume', { params: { path: { jobId } } }),
			{
				setBusy: (busy) => (isResuming = busy),
				cooldown,
				fallback: m.admin_jobDetail_resumeError()
			}
		);
		if (!succeeded) return;

		toast.success(m.admin_jobDetail_resumeSuccess());
		await refreshAll();
	}

	async function deleteJob() {
		const succeeded = await runAdminAction(
			() => browserClient.DELETE('/api/v1/admin/jobs/{jobId}', { params: { path: { jobId } } }),
			{
				setBusy: (busy) => (isDeleting = busy),
				getDialog: () => deleteDialog,
				cooldown,
				fallback: m.admin_jobDetail_deleteError()
			}
		);
		if (!succeeded) return;

		deleteDialogOpen = false;
		toast.success(m.admin_jobDetail_deleteSuccess());
		await goto(resolve(adminRoutes.jobs.path));
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_jobDetail_actions()}</Card.Title>
		<Card.Description>{m.admin_jobDetail_actionsDescription()}</Card.Description>
	</Card.Header>
	<Card.Content>
		<div class="flex flex-col gap-2">
			<!-- Trigger -->
			<Dialog.Root bind:open={triggerDialogOpen}>
				<Dialog.Trigger>
					{#snippet child({ props })}
						<Button variant="outline" class="min-h-11 w-full justify-start" {...props}>
							<Play class="me-2 h-4 w-4" />
							{m.admin_jobDetail_trigger()}
						</Button>
					{/snippet}
				</Dialog.Trigger>
				<Dialog.Content bind:ref={triggerDialog}>
					<Dialog.Header>
						<Dialog.Title>{m.admin_jobDetail_trigger()}</Dialog.Title>
						<Dialog.Description>{m.admin_jobDetail_triggerConfirm()}</Dialog.Description>
					</Dialog.Header>
					<Dialog.Footer class="flex-col-reverse sm:flex-row">
						<Button class="min-h-11" variant="outline" onclick={() => (triggerDialogOpen = false)}>
							{m.common_cancel()}
						</Button>
						<Button
							class="min-h-11"
							disabled={isTriggering || cooldown.active}
							onclick={triggerJob}
						>
							{#if cooldown.active}
								{m.common_waitSeconds({ seconds: cooldown.remaining })}
							{:else}
								{#if isTriggering}
									<Loader2 class="me-2 h-4 w-4 animate-spin" />
								{/if}
								{m.admin_jobDetail_trigger()}
							{/if}
						</Button>
					</Dialog.Footer>
				</Dialog.Content>
			</Dialog.Root>

			<!-- Pause / Resume -->
			{#if isPaused}
				<Button
					variant="outline"
					class="min-h-11 w-full justify-start"
					disabled={isResuming || cooldown.active}
					onclick={resumeJob}
				>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else if isResuming}
						<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{m.admin_jobDetail_resume()}
					{:else}
						<RotateCcw class="me-2 h-4 w-4" />
						{m.admin_jobDetail_resume()}
					{/if}
				</Button>
			{:else}
				<Button
					variant="outline"
					class="min-h-11 w-full justify-start"
					disabled={isPausing || cooldown.active}
					onclick={pauseJob}
				>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else if isPausing}
						<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{m.admin_jobDetail_pause()}
					{:else}
						<Pause class="me-2 h-4 w-4" />
						{m.admin_jobDetail_pause()}
					{/if}
				</Button>
			{/if}

			<!-- Delete -->
			<AlertDialog.Root bind:open={deleteDialogOpen}>
				<AlertDialog.Trigger>
					{#snippet child({ props })}
						<Button
							variant="outline"
							class="min-h-11 w-full justify-start text-destructive hover:text-destructive"
							{...props}
						>
							<Trash2 class="me-2 h-4 w-4" />
							{m.admin_jobDetail_delete()}
						</Button>
					{/snippet}
				</AlertDialog.Trigger>
				<AlertDialog.Content bind:ref={deleteDialog}>
					<AlertDialog.Header>
						<AlertDialog.Title>{m.admin_jobDetail_delete()}</AlertDialog.Title>
						<AlertDialog.Description class="wrap-anywhere">
							{m.admin_jobDetail_deleteConfirm({ jobId })}
						</AlertDialog.Description>
					</AlertDialog.Header>
					<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
						<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
						<AlertDialog.Action
							class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
							disabled={isDeleting || cooldown.active}
							onclick={deleteJob}
						>
							{#if cooldown.active}
								{m.common_waitSeconds({ seconds: cooldown.remaining })}
							{:else}
								{#if isDeleting}
									<Loader2 class="me-2 h-4 w-4 animate-spin" />
								{/if}
								{m.common_delete()}
							{/if}
						</AlertDialog.Action>
					</AlertDialog.Footer>
				</AlertDialog.Content>
			</AlertDialog.Root>
		</div>
	</Card.Content>
</Card.Root>
