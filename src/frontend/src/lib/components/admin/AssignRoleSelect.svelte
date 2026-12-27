<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import * as Select from '#lib/components/ui/select';
	import { runAccessAction } from './access-action';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { Loader2, Plus } from '@lucide/svelte';
	import type { AssignableRole } from '#lib/types';
	import type { Cooldown } from '#lib/state';
	import { hasAssignableRole, isPlatformScoped } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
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
	let selectedRoleId = $state('');

	let platformRoles = $derived(roles.filter(isPlatformScoped));
	let anyAssignable = $derived(hasAssignableRole(platformRoles));

	let selected = $derived(
		platformRoles.find((role) => role.id === selectedRoleId && role.canAssign)
	);

	async function assignRole() {
		if (!selected) return;
		const roleId = selected.id;
		const succeeded = await runAccessAction(
			() =>
				browserClient.PUT('/api/v1/admin/users/{id}/role-assignments/{roleId}', {
					params: { path: { id: userId, roleId } }
				}),
			{
				setBusy: (busy) => (isAssigning = busy),
				cooldown,
				fallback: m.admin_userDetail_roleAssignError()
			}
		);
		if (!succeeded) return;
		toast.success(m.admin_userDetail_roleAssigned());
		selectedRoleId = '';
		await refreshAll();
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
			<Select.Root type="single" bind:value={selectedRoleId}>
				<Select.Trigger
					id="role-select"
					class="min-h-11"
					aria-describedby="role-select-description"
				>
					{#if selected}
						<span class="truncate">{selected.name}</span>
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
					<AssignRoleOptions roles={platformRoles} {callerRank} />
				</Select.Content>
			</Select.Root>
		</div>
		<Button
			class="min-h-11 w-full @sm:w-auto @sm:shrink-0"
			disabled={!selected || isAssigning || cooldown.active}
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
