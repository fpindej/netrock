<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import { Button } from '#lib/components/ui/button';
	import { Loader2, Trash2 } from '@lucide/svelte';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config';
	import type { Cooldown } from '#lib/state';
	import * as m from '#lib/paraglide/messages';
	import { runAccessAction } from './access-action';

	interface Props {
		roleId: string;
		roleName: string;
		cooldown: Cooldown;
		/** The role still has users, so the delete button is shown disabled. */
		blocked?: boolean;
		permissionsDirty?: boolean;
		/** How many users hold the role; named next to the button while it is blocked. */
		userCount?: number;
	}

	let {
		roleId,
		roleName,
		cooldown,
		blocked = false,
		permissionsDirty = false,
		userCount = 0
	}: Props = $props();

	let deleteDialogOpen = $state(false);
	let deleteDialog = $state<HTMLElement | null>(null);
	let isDeleting = $state(false);

	async function deleteRole() {
		if (blocked || permissionsDirty) return;
		const succeeded = await runAccessAction(
			() => browserClient.DELETE('/api/v1/admin/roles/{id}', { params: { path: { id: roleId } } }),
			{
				setBusy: (busy) => (isDeleting = busy),
				getDialog: () => deleteDialog,
				cooldown,
				fallback: m.admin_roles_deleteError()
			}
		);
		if (!succeeded) return;

		deleteDialogOpen = false;
		toast.success(m.admin_roles_deleteSuccess());
		await goto(resolve(adminRoutes.roles.path));
	}
</script>

<Card.Root class="border-destructive">
	<Card.Header>
		<Card.Title>{m.common_dangerZone()}</Card.Title>
		<Card.Description>{m.admin_roles_deleteDescription()}</Card.Description>
	</Card.Header>
	<Card.Content>
		<div class="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-end">
			{#if blocked || permissionsDirty}
				<p id="role-delete-blocked" class="text-sm text-muted-foreground sm:me-auto">
					{blocked
						? m.admin_roles_deleteBlocked({ count: userCount })
						: m.admin_roles_discardBeforeDelete()}
				</p>
			{/if}
			<AlertDialog.Root bind:open={deleteDialogOpen}>
				<AlertDialog.Trigger>
					{#snippet child({ props })}
						<Button
							variant="destructive"
							class="min-h-11 w-full sm:w-auto"
							{...props}
							disabled={blocked || permissionsDirty}
							aria-describedby={blocked || permissionsDirty ? 'role-delete-blocked' : undefined}
						>
							<Trash2 class="me-2 h-4 w-4" />
							{m.admin_roles_deleteRole()}
						</Button>
					{/snippet}
				</AlertDialog.Trigger>
				<AlertDialog.Content bind:ref={deleteDialog}>
					<AlertDialog.Header>
						<AlertDialog.Title>{m.admin_roles_deleteConfirmTitle()}</AlertDialog.Title>
						<AlertDialog.Description class="wrap-anywhere">
							{m.admin_roles_deleteConfirmDescription({ role: roleName })}
						</AlertDialog.Description>
					</AlertDialog.Header>
					<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
						<AlertDialog.Cancel class="min-h-11">{m.common_cancel()}</AlertDialog.Cancel>
						<AlertDialog.Action
							class="min-h-11 bg-destructive text-destructive-foreground shadow-sm hover:bg-destructive/90"
							disabled={blocked || permissionsDirty || isDeleting || cooldown.active}
							onclick={deleteRole}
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
