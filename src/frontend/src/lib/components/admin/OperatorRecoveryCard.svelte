<script lang="ts">
	import { refreshAll } from '$app/navigation';
	import { Loader2, Unlock } from '@lucide/svelte';
	import { browserClient } from '#lib/api';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import { toast } from '#lib/components/ui/sonner';
	import * as m from '#lib/paraglide/messages';
	import type { Cooldown } from '#lib/state';
	import type { AdminUser, OperatorRecovery } from '#lib/types';
	import { formatAuditDateFull, getUserDisplayName } from '#lib/utils';
	import { runAccessAction } from './access-action';

	interface Props {
		user: AdminUser;
		recovery: OperatorRecovery;
		cooldown: Cooldown;
	}

	let { user, recovery, cooldown }: Props = $props();
	let open = $state(false);
	let busy = $state(false);
	let dialog = $state<HTMLElement | null>(null);

	async function recover() {
		if (typeof recovery === 'string' || recovery.userId !== user.id || busy || cooldown.active)
			return;
		const { userId: id, lockId } = recovery;
		const succeeded = await runAccessAction(
			() =>
				browserClient.POST('/api/v1/admin/platform-operators/{id}/locks/{lockId}/recover', {
					params: { path: { id, lockId } }
				}),
			{
				setBusy: (value) => (busy = value),
				getDialog: () => dialog,
				cooldown,
				fallback: m.admin_userDetail_recoveryFailed()
			}
		);
		if (!succeeded) return;
		open = false;
		toast.success(m.admin_userDetail_recoverySuccess());
		await refreshAll();
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_userDetail_recoveryTitle()}</Card.Title>
		<Card.Description>
			{#if recovery === 'signIn'}
				{m.admin_userDetail_recoverySignIn()}
			{:else if recovery === 'unavailable' || recovery.userId !== user.id}
				{m.admin_userDetail_recoveryUnavailable()}
			{:else}
				{m.admin_userDetail_recoveryLocked({ date: formatAuditDateFull(recovery.lockedAt, 'UTC') })}
			{/if}
		</Card.Description>
	</Card.Header>
	{#if typeof recovery !== 'string' && recovery.userId === user.id}
		<Card.Content class="flex justify-end">
			<AlertDialog.Root bind:open>
				<AlertDialog.Trigger>
					{#snippet child({ props })}
						<Button variant="outline" class="min-h-11 w-full sm:w-auto" disabled={busy} {...props}>
							<Unlock class="me-2 h-4 w-4" aria-hidden="true" />
							{m.admin_userDetail_recoverOperator()}
						</Button>
					{/snippet}
				</AlertDialog.Trigger>
				<AlertDialog.Content bind:ref={dialog}>
					<AlertDialog.Header>
						<AlertDialog.Title class="wrap-anywhere">
							{m.admin_userDetail_recoveryConfirm({ name: getUserDisplayName(user) })}
						</AlertDialog.Title>
						<AlertDialog.Description>
							{m.admin_userDetail_recoveryDescription()}
						</AlertDialog.Description>
					</AlertDialog.Header>
					<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
						<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
						<AlertDialog.Action
							class="min-h-11"
							disabled={busy || cooldown.active}
							onclick={recover}
						>
							{#if busy}<Loader2 class="me-2 h-4 w-4 animate-spin" aria-hidden="true" />{/if}
							{cooldown.active
								? m.common_waitSeconds({ seconds: cooldown.remaining })
								: m.admin_userDetail_recoverOperator()}
						</AlertDialog.Action>
					</AlertDialog.Footer>
				</AlertDialog.Content>
			</AlertDialog.Root>
		</Card.Content>
	{/if}
</Card.Root>
