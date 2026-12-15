<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config/index.ts';
	import { createCooldown } from '#lib/state/index.ts';
	import { Play, Pause, RotateCcw, Trash2, Loader2 } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';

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
	let deleteDialogOpen = $state(false);
	const cooldown = createCooldown();

	async function triggerJob() {
		isTriggering = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/jobs/{jobId}/trigger', {
			params: { path: { jobId } }
		});
		isTriggering = false;
		triggerDialogOpen = false;

		if (response.ok) {
			toast.success(m.admin_jobDetail_triggerSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_jobDetail_triggerError()
			});
		}
	}

	async function pauseJob() {
		isPausing = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/jobs/{jobId}/pause', {
			params: { path: { jobId } }
		});
		isPausing = false;

		if (response.ok) {
			toast.success(m.admin_jobDetail_pauseSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_jobDetail_pauseError()
			});
		}
	}

	async function resumeJob() {
		isResuming = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/jobs/{jobId}/resume', {
			params: { path: { jobId } }
		});
		isResuming = false;

		if (response.ok) {
			toast.success(m.admin_jobDetail_resumeSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_jobDetail_resumeError()
			});
		}
	}

	async function deleteJob() {
		isDeleting = true;
		const { response, error } = await browserClient.DELETE('/api/v1/admin/jobs/{jobId}', {
			params: { path: { jobId } }
		});
		isDeleting = false;
		deleteDialogOpen = false;

		if (response.ok) {
			toast.success(m.admin_jobDetail_deleteSuccess());
			await goto(resolve(adminRoutes.jobs.path));
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_jobDetail_deleteError()
			});
		}
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_jobDetail_actions()}</Card.Title>
		<Card.Description>{m.admin_jobDetail_actionsDescription()}</Card.Description>
	</Card.Header>
	<Card.Content>
		<div class="flex flex-col gap-2 sm:flex-row sm:flex-wrap sm:justify-end">
			<!-- Trigger -->
			<Dialog.Root bind:open={triggerDialogOpen}>
				<Dialog.Trigger>
					{#snippet child({ props })}
						<Button variant="outline" class="w-full sm:w-auto" {...props}>
							<Play class="me-2 h-4 w-4" />
							{m.admin_jobDetail_trigger()}
						</Button>
					{/snippet}
				</Dialog.Trigger>
				<Dialog.Content>
					<Dialog.Header>
						<Dialog.Title>{m.admin_jobDetail_trigger()}</Dialog.Title>
						<Dialog.Description>{m.admin_jobDetail_triggerConfirm()}</Dialog.Description>
					</Dialog.Header>
					<Dialog.Footer class="flex-col-reverse sm:flex-row">
						<Button variant="outline" onclick={() => (triggerDialogOpen = false)}>
							{m.common_cancel()}
						</Button>
						<Button disabled={isTriggering || cooldown.active} onclick={triggerJob}>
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
					class="w-full sm:w-auto"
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
					class="w-full sm:w-auto"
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
			<Dialog.Root bind:open={deleteDialogOpen}>
				<Dialog.Trigger>
					{#snippet child({ props })}
						<Button variant="destructive" class="w-full sm:w-auto" {...props}>
							<Trash2 class="me-2 h-4 w-4" />
							{m.admin_jobDetail_delete()}
						</Button>
					{/snippet}
				</Dialog.Trigger>
				<Dialog.Content>
					<Dialog.Header>
						<Dialog.Title>{m.admin_jobDetail_delete()}</Dialog.Title>
						<Dialog.Description>{m.admin_jobDetail_deleteConfirm()}</Dialog.Description>
					</Dialog.Header>
					<Dialog.Footer class="flex-col-reverse sm:flex-row">
						<Button variant="outline" onclick={() => (deleteDialogOpen = false)}>
							{m.common_cancel()}
						</Button>
						<Button
							variant="destructive"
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
						</Button>
					</Dialog.Footer>
				</Dialog.Content>
			</Dialog.Root>
		</div>
	</Card.Content>
</Card.Root>
