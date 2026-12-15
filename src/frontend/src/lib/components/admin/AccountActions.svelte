<script lang="ts">
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import * as AlertDialog from '#lib/components/ui/alert-dialog/index.ts';
	import { Separator } from '#lib/components/ui/separator/index.ts';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config/index.ts';
	import { Loader2, Lock, Unlock, Trash2, KeyRound } from '@lucide/svelte';
	import type { AdminUser } from '#lib/types/index.ts';
	import type { Cooldown } from '#lib/state/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		user: AdminUser;
		canManage: boolean;
		cooldown: Cooldown;
	}

	let { user, canManage, cooldown }: Props = $props();

	let lockDialogOpen = $state(false);
	let deleteDialogOpen = $state(false);
	let resetDialogOpen = $state(false);
	let isLocking = $state(false);
	let isUnlocking = $state(false);
	let isDeleting = $state(false);
	let isSendingReset = $state(false);

	async function lockUser() {
		isLocking = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/users/{id}/lock', {
			params: { path: { id: user.id } }
		});
		isLocking = false;

		if (response.ok) {
			// Close before the reload: a locked user swaps this button (and its dialog) for Unlock.
			lockDialogOpen = false;
			toast.success(m.admin_userDetail_lockSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_userDetail_lockError()
			});
		}
	}

	async function unlockUser() {
		isUnlocking = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/users/{id}/unlock', {
			params: { path: { id: user.id } }
		});
		isUnlocking = false;

		if (response.ok) {
			toast.success(m.admin_userDetail_unlockSuccess());
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_userDetail_unlockError()
			});
		}
	}

	async function deleteUser() {
		isDeleting = true;
		const { response, error } = await browserClient.DELETE('/api/v1/admin/users/{id}', {
			params: { path: { id: user.id } }
		});
		isDeleting = false;
		deleteDialogOpen = false;

		if (response.ok) {
			toast.success(m.admin_userDetail_deleteSuccess());
			await goto(resolve(adminRoutes.users.path));
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_userDetail_deleteError()
			});
		}
	}

	async function sendPasswordReset() {
		isSendingReset = true;
		const { response, error } = await browserClient.POST(
			'/api/v1/admin/users/{id}/send-password-reset',
			{
				params: { path: { id: user.id } }
			}
		);
		isSendingReset = false;
		resetDialogOpen = false;

		if (response.ok) {
			toast.success(m.admin_userDetail_resetSuccess());
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_userDetail_resetError()
			});
		}
	}
</script>

{#if canManage}
	<Separator class="mt-4" />

	<div class="mt-4 flex flex-col gap-2 sm:flex-row sm:flex-wrap sm:justify-end">
		{#if user.isLockedOut}
			<Button
				variant="outline"
				class="min-h-11 w-full sm:w-auto"
				disabled={isUnlocking || cooldown.active}
				onclick={unlockUser}
			>
				{#if cooldown.active}
					{m.common_waitSeconds({ seconds: cooldown.remaining })}
				{:else if isUnlocking}
					<Loader2 class="me-2 h-4 w-4 animate-spin" />
					{m.admin_userDetail_unlockAccount()}
				{:else}
					<Unlock class="me-2 h-4 w-4" />
					{m.admin_userDetail_unlockAccount()}
				{/if}
			</Button>
		{:else}
			<!-- Locking signs the user out everywhere, so it asks first; unlocking stays one click. -->
			<AlertDialog.Root bind:open={lockDialogOpen}>
				<AlertDialog.Trigger>
					{#snippet child({ props })}
						<Button variant="outline" class="min-h-11 w-full sm:w-auto" {...props}>
							<Lock class="me-2 h-4 w-4" />
							{m.admin_userDetail_lockAccount()}
						</Button>
					{/snippet}
				</AlertDialog.Trigger>
				<AlertDialog.Content>
					<AlertDialog.Header>
						<AlertDialog.Title>{m.admin_userDetail_lockConfirmTitle()}</AlertDialog.Title>
						<AlertDialog.Description>
							{m.admin_userDetail_lockConfirmDescription()}
						</AlertDialog.Description>
					</AlertDialog.Header>
					<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
						<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
						<AlertDialog.Action
							class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
							disabled={isLocking || cooldown.active}
							onclick={(e: MouseEvent) => {
								// Stay open until the request resolves; lockUser closes it on success only.
								e.preventDefault();
								lockUser();
							}}
						>
							{#if cooldown.active}
								{m.common_waitSeconds({ seconds: cooldown.remaining })}
							{:else}
								{#if isLocking}
									<Loader2 class="me-2 h-4 w-4 animate-spin" />
								{/if}
								{m.admin_userDetail_lockAccount()}
							{/if}
						</AlertDialog.Action>
					</AlertDialog.Footer>
				</AlertDialog.Content>
			</AlertDialog.Root>
		{/if}

		<Dialog.Root bind:open={resetDialogOpen}>
			<Dialog.Trigger>
				{#snippet child({ props })}
					<Button variant="outline" class="min-h-11 w-full sm:w-auto" {...props}>
						<KeyRound class="me-2 h-4 w-4" />
						{m.admin_userDetail_sendPasswordReset()}
					</Button>
				{/snippet}
			</Dialog.Trigger>
			<Dialog.Content>
				<Dialog.Header>
					<Dialog.Title>{m.admin_userDetail_resetConfirmTitle()}</Dialog.Title>
					<Dialog.Description>
						{m.admin_userDetail_resetConfirmDescription()}
					</Dialog.Description>
				</Dialog.Header>
				<Dialog.Footer class="flex-col-reverse sm:flex-row">
					<Button variant="outline" class="min-h-11" onclick={() => (resetDialogOpen = false)}>
						{m.common_cancel()}
					</Button>
					<Button
						class="min-h-11"
						disabled={isSendingReset || cooldown.active}
						onclick={sendPasswordReset}
					>
						{#if cooldown.active}
							{m.common_waitSeconds({ seconds: cooldown.remaining })}
						{:else}
							{#if isSendingReset}
								<Loader2 class="me-2 h-4 w-4 animate-spin" />
							{/if}
							{m.admin_userDetail_sendPasswordReset()}
						{/if}
					</Button>
				</Dialog.Footer>
			</Dialog.Content>
		</Dialog.Root>

		<AlertDialog.Root bind:open={deleteDialogOpen}>
			<AlertDialog.Trigger>
				{#snippet child({ props })}
					<Button variant="destructive" class="min-h-11 w-full sm:w-auto" {...props}>
						<Trash2 class="me-2 h-4 w-4" />
						{m.admin_userDetail_deleteAccount()}
					</Button>
				{/snippet}
			</AlertDialog.Trigger>
			<AlertDialog.Content>
				<AlertDialog.Header>
					<AlertDialog.Title>{m.admin_userDetail_deleteConfirmTitle()}</AlertDialog.Title>
					<AlertDialog.Description>
						{m.admin_userDetail_deleteConfirmDescription()}
					</AlertDialog.Description>
				</AlertDialog.Header>
				<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
					<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
					<AlertDialog.Action
						class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
						disabled={isDeleting || cooldown.active}
						onclick={(e: MouseEvent) => {
							e.preventDefault();
							deleteUser();
						}}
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
{/if}
