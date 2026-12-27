<script lang="ts">
	import { onDestroy } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import { Button, buttonVariants } from '#lib/components/ui/button';
	import { toast } from '#lib/components/ui/sonner';
	import { createCooldown } from '#lib/state';
	import type { WorkspaceEntry } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		entry: WorkspaceEntry;
	}

	let { entry }: Props = $props();
	const suspending = $derived(entry.status === 'Active');
	const label = $derived(suspending ? m.workspace_catalog_suspend() : m.workspace_catalog_resume());
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();
	let open = $state(false);
	let pending = $state(false);

	async function confirm(event: MouseEvent) {
		event.preventDefault();
		if (pending || cooldown.active) return;
		pending = true;
		try {
			const options = { params: { path: { id: entry.id } }, signal: lifetime.signal };
			const { response, error } = suspending
				? await browserClient.POST('/api/v1/admin/workspaces/{id}/suspend', options)
				: await browserClient.POST('/api/v1/admin/workspaces/{id}/resume', options);
			if (lifetime.signal.aborted) return;
			if (response.status === 204) {
				toast.success(
					suspending
						? m.workspace_catalog_suspend_done({ name: entry.name })
						: m.workspace_catalog_resume_done({ name: entry.name })
				);
			} else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				if (response.status === 429 || getErrorCode(error) === 'workspace_change_busy') return;
			}
		} catch {
			if (lifetime.signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			pending = false;
		}
		open = false;
		await refreshAll();
	}
</script>

<AlertDialog.Root bind:open>
	<AlertDialog.Trigger>
		{#snippet child({ props })}
			<Button {...props} variant="outline" class={suspending ? 'text-destructive' : ''}>
				{label}
			</Button>
		{/snippet}
	</AlertDialog.Trigger>
	<AlertDialog.Content escapeKeydownBehavior={pending ? 'ignore' : 'close'}>
		<AlertDialog.Header>
			<AlertDialog.Title class="wrap-anywhere">
				{suspending
					? m.workspace_catalog_suspend_title({ name: entry.name })
					: m.workspace_catalog_resume_title({ name: entry.name })}
			</AlertDialog.Title>
			<AlertDialog.Description>
				{suspending ? m.workspace_catalog_suspend_hint() : m.workspace_catalog_resume_hint()}
				<span class="mt-3 block font-mono text-xs wrap-anywhere">{entry.id}</span>
			</AlertDialog.Description>
		</AlertDialog.Header>
		<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
			<AlertDialog.Cancel disabled={pending}>{m.common_cancel()}</AlertDialog.Cancel>
			<AlertDialog.Action
				class={suspending ? buttonVariants({ variant: 'destructive' }) : ''}
				disabled={pending || cooldown.active}
				onclick={confirm}
			>
				{cooldown.active ? m.common_waitSeconds({ seconds: cooldown.remaining }) : label}
			</AlertDialog.Action>
		</AlertDialog.Footer>
	</AlertDialog.Content>
</AlertDialog.Root>
