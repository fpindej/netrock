<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import * as Dialog from '#lib/components/ui/dialog';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import * as Card from '#lib/components/ui/card';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import { Loader2, Lock, Unlock, Trash2, KeyRound } from '@lucide/svelte';
	import { getUserDisplayName } from '#lib/utils';
	import type { AdminUser } from '#lib/types';
	import type { Cooldown } from '#lib/state';
	import * as m from '#lib/paraglide/messages';
	import { runAccessAction } from './access-action';

	interface Props {
		user: AdminUser;
		canManage: boolean;
		cooldown: Cooldown;
	}

	let { user, canManage, cooldown }: Props = $props();

	let displayName = $derived(getUserDisplayName(user));
	let lockDialogOpen = $state(false);
	let lockDialog = $state<HTMLElement | null>(null);
	let deleteDialogOpen = $state(false);
	let deleteDialog = $state<HTMLElement | null>(null);
	let resetDialogOpen = $state(false);
	let resetDialog = $state<HTMLElement | null>(null);
	let isLocking = $state(false);
	let isUnlocking = $state(false);
	let isDeleting = $state(false);
	let isSendingReset = $state(false);

	async function lockUser() {
		const succeeded = await runAccessAction(
			() =>
				browserClient.POST('/api/v1/admin/users/{id}/lock', { params: { path: { id: user.id } } }),
			{
				setBusy: (busy) => (isLocking = busy),
				getDialog: () => lockDialog,
				cooldown,
				fallback: m.admin_userDetail_lockError()
			}
		);
		if (!succeeded) return;

		// Close before the reload: a locked user swaps this button (and its dialog) for Unlock.
		lockDialogOpen = false;
		toast.success(m.admin_userDetail_lockSuccess());
		await refreshAll();
	}

	async function unlockUser() {
		const succeeded = await runAccessAction(
			() =>
				browserClient.POST('/api/v1/admin/users/{id}/unlock', {
					params: { path: { id: user.id } }
				}),
			{
				setBusy: (busy) => (isUnlocking = busy),
				cooldown,
				fallback: m.admin_userDetail_unlockError()
			}
		);
		if (!succeeded) return;

		toast.success(m.admin_userDetail_unlockSuccess());
		await refreshAll();
	}

	async function deleteUser() {
		const succeeded = await runAccessAction(
			() => browserClient.DELETE('/api/v1/admin/users/{id}', { params: { path: { id: user.id } } }),
			{
				setBusy: (busy) => (isDeleting = busy),
				getDialog: () => deleteDialog,
				cooldown,
				fallback: m.admin_userDetail_deleteError()
			}
		);
		if (!succeeded) return;

		deleteDialogOpen = false;
		toast.success(m.admin_userDetail_deleteSuccess());
		await goto(resolve(adminRoutes.users.path));
	}

	async function sendPasswordReset() {
		const succeeded = await runAccessAction(
			() =>
				browserClient.POST('/api/v1/admin/users/{id}/send-password-reset', {
					params: { path: { id: user.id } }
				}),
			{
				setBusy: (busy) => (isSendingReset = busy),
				getDialog: () => resetDialog,
				cooldown,
				fallback: m.admin_userDetail_resetError()
			}
		);
		if (!succeeded) return;

		resetDialogOpen = false;
		toast.success(m.admin_userDetail_resetSuccess());
	}
</script>

{#if canManage}
	<div class="space-y-4 sm:space-y-5">
		<Card.Root>
			<Card.Header><Card.Title>{m.admin_userDetail_accountAccess()}</Card.Title></Card.Header>
			<Card.Content>
				<div class="flex flex-col gap-2 sm:flex-row sm:flex-wrap sm:justify-end">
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
						<Dialog.Content bind:ref={resetDialog}>
							<Dialog.Header>
								<Dialog.Title>{m.admin_userDetail_resetConfirmTitle()}</Dialog.Title>
								<Dialog.Description class="wrap-anywhere">
									{m.admin_userDetail_resetConfirmDescription({ name: displayName })}
								</Dialog.Description>
							</Dialog.Header>
							<Dialog.Footer class="flex-col-reverse sm:flex-row">
								<Button
									variant="outline"
									class="min-h-11"
									onclick={() => (resetDialogOpen = false)}
								>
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
				</div>
			</Card.Content>
		</Card.Root>
		<Card.Root class="border-destructive">
			<Card.Header>
				<Card.Title>{m.common_dangerZone()}</Card.Title>
				<Card.Description>{m.admin_userDetail_dangerDescription()}</Card.Description>
			</Card.Header>
			<Card.Content>
				<div class="flex flex-col gap-2 sm:flex-row sm:flex-wrap sm:justify-end">
					{#if !user.isLockedOut}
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
							<AlertDialog.Content bind:ref={lockDialog}>
								<AlertDialog.Header>
									<AlertDialog.Title>{m.admin_userDetail_lockConfirmTitle()}</AlertDialog.Title>
									<AlertDialog.Description class="wrap-anywhere">
										{m.admin_userDetail_lockConfirmDescription({ name: displayName })}
									</AlertDialog.Description>
								</AlertDialog.Header>
								<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
									<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
									<AlertDialog.Action
										class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
										disabled={isLocking || cooldown.active}
										onclick={lockUser}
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

					<AlertDialog.Root bind:open={deleteDialogOpen}>
						<AlertDialog.Trigger>
							{#snippet child({ props })}
								<Button variant="destructive" class="min-h-11 w-full sm:w-auto" {...props}>
									<Trash2 class="me-2 h-4 w-4" />
									{m.admin_userDetail_deleteAccount()}
								</Button>
							{/snippet}
						</AlertDialog.Trigger>
						<AlertDialog.Content bind:ref={deleteDialog}>
							<AlertDialog.Header>
								<AlertDialog.Title>{m.admin_userDetail_deleteConfirmTitle()}</AlertDialog.Title>
								<AlertDialog.Description class="wrap-anywhere">
									{m.admin_userDetail_deleteConfirmDescription({ name: displayName })}
								</AlertDialog.Description>
							</AlertDialog.Header>
							<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
								<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
								<AlertDialog.Action
									class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
									disabled={isDeleting || cooldown.active}
									onclick={deleteUser}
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
	</div>
{/if}
