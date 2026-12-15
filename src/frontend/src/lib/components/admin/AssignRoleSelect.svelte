<script lang="ts">
	import { Button } from '#lib/components/ui/button/index.ts';
	import * as Select from '#lib/components/ui/select/index.ts';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import { Loader2, Plus } from '@lucide/svelte';
	import type { AssignableRole } from '#lib/types/index.ts';
	import type { Cooldown } from '#lib/state/index.ts';
	import { hasAssignableRole } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import AssignRoleOptions from './AssignRoleOptions.svelte';

	interface Props {
		userId: string;
		/** Every role the user does not hold, in the server's order, each with `canAssign`. */
		roles: AssignableRole[];
		/** The caller's rank, from the role assignment; places the "Your level" divider only, never shown. */
		callerRank: number;
		cooldown: Cooldown;
	}

	let { userId, roles, callerRank, cooldown }: Props = $props();

	let isAssigning = $state(false);
	let selectedRole = $state('');

	let anyAssignable = $derived(hasAssignableRole(roles));

	async function assignRole() {
		if (!selectedRole) return;
		isAssigning = true;
		const { response, error } = await browserClient.POST('/api/v1/admin/users/{id}/roles', {
			params: { path: { id: userId } },
			body: { role: selectedRole }
		});
		isAssigning = false;

		if (response.ok) {
			toast.success(m.admin_userDetail_roleAssigned());
			selectedRole = '';
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_userDetail_roleAssignError(),
				messagesByCode: {
					admin_email_verification_required: m.admin_userDetail_emailVerificationRequired,
					admin_role_assign_escalation: m.admin_userDetail_roleAssignEscalation
				}
			});
		}
	}
</script>

<!-- Lays out on the card's width, not the viewport: from lg the card is half the page. -->
<div class="@container mt-4 space-y-2">
	<div class="space-y-0.5">
		<label for="role-select" class="block text-sm font-medium">
			{m.admin_userDetail_assignRole()}
		</label>
		<p id="role-select-description" class="text-xs text-muted-foreground">
			{m.admin_userDetail_assignOrdered()}
		</p>
	</div>
	<div class="flex flex-col gap-2 @sm:flex-row @sm:items-start">
		<div class="min-w-0 flex-1">
			<Select.Root type="single" bind:value={selectedRole}>
				<Select.Trigger
					id="role-select"
					class="min-h-11"
					aria-describedby="role-select-description"
				>
					{#if selectedRole}
						<span class="truncate">{selectedRole}</span>
					{:else}
						<span class="truncate text-muted-foreground">
							{anyAssignable
								? m.admin_userDetail_selectRole()
								: m.admin_userDetail_noAssignableRoles()}
						</span>
					{/if}
				</Select.Trigger>
				<Select.Content
					align="start"
					class="max-h-[min(24rem,var(--bits-select-content-available-height))] w-[max(var(--bits-select-anchor-width),min(22rem,var(--bits-select-content-available-width),calc(100vw-2rem)))] overflow-y-auto"
				>
					<AssignRoleOptions {roles} {callerRank} />
				</Select.Content>
			</Select.Root>
		</div>
		<Button
			class="min-h-11 w-full @sm:w-auto @sm:shrink-0"
			disabled={!selectedRole || isAssigning || cooldown.active}
			onclick={assignRole}
		>
			{#if cooldown.active}
				{m.common_waitSeconds({ seconds: cooldown.remaining })}
			{:else if isAssigning}
				<Loader2 class="me-1 h-4 w-4 animate-spin" aria-hidden="true" />
				{m.admin_userDetail_assignRole()}
			{:else}
				<Plus class="me-1 h-4 w-4" aria-hidden="true" />
				{m.admin_userDetail_assignRole()}
			{/if}
		</Button>
	</div>
</div>
