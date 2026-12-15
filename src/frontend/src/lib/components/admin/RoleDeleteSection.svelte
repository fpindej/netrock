<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { Loader2, Trash2 } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes } from '#lib/config/index.ts';
	import type { Cooldown } from '#lib/state/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import { roleAuthorityErrorMessages } from './role-errors';

	interface Props {
		roleId: string;
		cooldown: Cooldown;
		/** The role still has users, so the delete button is shown disabled. */
		blocked?: boolean;
		/** How many users hold the role; named next to the button while it is blocked. */
		userCount?: number;
	}

	let { roleId, cooldown, blocked = false, userCount = 0 }: Props = $props();

	let deleteDialogOpen = $state(false);
	let isDeleting = $state(false);

	async function deleteRole() {
		isDeleting = true;
		const { response, error } = await browserClient.DELETE('/api/v1/admin/roles/{id}', {
			params: { path: { id: roleId } }
		});
		isDeleting = false;
		deleteDialogOpen = false;

		if (response.ok) {
			toast.success(m.admin_roles_deleteSuccess());
			await goto(resolve(adminRoutes.roles.path));
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_roles_deleteError(),
				messagesByCode: roleAuthorityErrorMessages
			});
		}
	}
</script>

<Card.Root class="border-destructive">
	<Card.Header>
		<Card.Title>{m.common_dangerZone()}</Card.Title>
		<Card.Description>{m.admin_roles_deleteDescription()}</Card.Description>
	</Card.Header>
	<Card.Content>
		<div class="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-end">
			{#if blocked}
				<p id="role-delete-blocked" class="text-sm text-muted-foreground sm:me-auto">
					{m.admin_roles_deleteBlocked({ count: userCount })}
				</p>
			{/if}
			<Dialog.Root bind:open={deleteDialogOpen}>
				<Dialog.Trigger>
					{#snippet child({ props })}
						<Button
							variant="destructive"
							class="min-h-11 w-full sm:w-auto"
							{...props}
							disabled={blocked}
							aria-describedby={blocked ? 'role-delete-blocked' : undefined}
						>
							<Trash2 class="me-2 h-4 w-4" />
							{m.admin_roles_deleteRole()}
						</Button>
					{/snippet}
				</Dialog.Trigger>
				<Dialog.Content>
					<Dialog.Header>
						<Dialog.Title>{m.admin_roles_deleteConfirmTitle()}</Dialog.Title>
						<Dialog.Description>
							{m.admin_roles_deleteConfirmDescription()}
						</Dialog.Description>
					</Dialog.Header>
					<Dialog.Footer class="flex-col-reverse sm:flex-row">
						<Button variant="outline" class="min-h-11" onclick={() => (deleteDialogOpen = false)}>
							{m.common_cancel()}
						</Button>
						<Button
							variant="destructive"
							class="min-h-11"
							disabled={isDeleting || cooldown.active}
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
						</Button>
					</Dialog.Footer>
				</Dialog.Content>
			</Dialog.Root>
		</div>
	</Card.Content>
</Card.Root>
