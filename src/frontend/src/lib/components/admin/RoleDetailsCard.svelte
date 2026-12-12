<script lang="ts">
	import { FieldError, ReadOnlyNotice } from '$lib/components/common';
	import * as Card from '$lib/components/ui/card';
	import { Button } from '$lib/components/ui/button';
	import { Input } from '$lib/components/ui/input';
	import { Label } from '$lib/components/ui/label';
	import { Loader2, Save } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '$lib/api';
	import { toast } from '$lib/components/ui/sonner';
	import { invalidateAll } from '$app/navigation';
	import { createFieldShakes } from '$lib/state';
	import type { Cooldown } from '$lib/state';
	import { buildUpdateRoleBody } from '$lib/utils';
	import * as m from '$lib/paraglide/messages';
	import { roleAuthorityErrorMessages } from './role-errors';
	import RoleRankHelp from './RoleRankHelp.svelte';

	interface Props {
		roleId: string;
		name: string;
		description: string;
		/** The role's hierarchy rank; a number input's value, so `null` while the field is empty. */
		rank: number | null;
		isSystem: boolean;
		canEditName: boolean;
		canEditDescription: boolean;
		/** Whether the rank is sent on save; never true for a role the caller cannot manage. */
		canEditRank: boolean;
		/** The built-in tenant ranks for the rank help text (`formatBuiltInTenantRoleRanks`). */
		builtInRanks: string;
		/** Explains why some or all fields are read-only; hidden when absent. */
		notice?: string;
		cooldown: Cooldown;
	}

	let {
		roleId,
		name = $bindable(),
		description = $bindable(),
		rank = $bindable(),
		isSystem,
		canEditName,
		canEditDescription,
		canEditRank,
		builtInRanks,
		notice,
		cooldown
	}: Props = $props();

	let isSaving = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const fieldShakes = createFieldShakes();

	/** The rank field's hint: why a system role's rank is fixed, or the help for an editable rank. */
	let rankHintId = $derived(
		isSystem ? 'role-rank-readonly' : canEditRank ? 'role-rank-help' : undefined
	);
	let rankDescribedBy = $derived(
		[fieldErrors.rank ? 'role-rank-error' : undefined, rankHintId]
			.filter((id) => id !== undefined)
			.join(' ') || undefined
	);

	async function saveRole() {
		const request = buildUpdateRoleBody({ name, description, rank, canEditName, canEditRank });
		if (request.rankInvalid) {
			fieldErrors = { rank: m.admin_roles_rankInvalid() };
			fieldShakes.triggerFields(['rank']);
			return;
		}
		isSaving = true;
		fieldErrors = {};
		const { response, error } = await browserClient.PUT('/api/v1/admin/roles/{id}', {
			params: { path: { id: roleId } },
			body: request.body
		});
		isSaving = false;

		if (response.ok) {
			toast.success(m.admin_roles_updateSuccess());
			await invalidateAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_roles_updateError(),
				messagesByCode: roleAuthorityErrorMessages,
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			});
		}
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.admin_roles_detailTitle()}</Card.Title>
		<Card.Description>{m.admin_roles_detailDescription()}</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-4">
		{#if notice}
			<ReadOnlyNotice message={notice} />
		{/if}
		<div>
			<Label for="role-name">{m.admin_roles_name()}</Label>
			<Input
				id="role-name"
				bind:value={name}
				disabled={!canEditName}
				maxlength={50}
				class={fieldShakes.class('name')}
				aria-invalid={!!fieldErrors.name}
				aria-describedby={fieldErrors.name ? 'role-name-error' : undefined}
			/>
			<FieldError id="role-name-error" message={fieldErrors.name} class="mt-1" />
			{#if isSystem}
				<p class="mt-1 text-xs text-muted-foreground">{m.admin_roles_systemNameReadonly()}</p>
			{/if}
		</div>
		<div>
			<Label for="role-desc">{m.admin_roles_descriptionLabel()}</Label>
			<Input
				id="role-desc"
				bind:value={description}
				disabled={!canEditDescription}
				maxlength={200}
				placeholder={m.admin_roles_descriptionPlaceholder()}
				class={fieldShakes.class('description')}
				aria-invalid={!!fieldErrors.description}
				aria-describedby={fieldErrors.description ? 'role-desc-error' : undefined}
			/>
			<FieldError id="role-desc-error" message={fieldErrors.description} class="mt-1" />
		</div>
		<div>
			<Label for="role-rank">{m.admin_roles_rank()}</Label>
			<Input
				id="role-rank"
				type="number"
				inputmode="numeric"
				min={0}
				step={1}
				bind:value={rank}
				disabled={!canEditRank}
				class={fieldShakes.class('rank')}
				aria-invalid={!!fieldErrors.rank}
				aria-describedby={rankDescribedBy}
			/>
			<FieldError id="role-rank-error" message={fieldErrors.rank} class="mt-1" />
			{#if isSystem}
				<p id="role-rank-readonly" class="mt-1 text-xs text-muted-foreground">
					{m.admin_roles_systemRankReadonly()}
				</p>
			{:else if canEditRank}
				<RoleRankHelp id="role-rank-help" {builtInRanks} />
			{/if}
		</div>
		{#if canEditDescription}
			<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
				<Button class="w-full sm:w-auto" disabled={isSaving || cooldown.active} onclick={saveRole}>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else if isSaving}
						<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{m.admin_roles_saveDetails()}
					{:else}
						<Save class="me-2 h-4 w-4" />
						{m.admin_roles_saveDetails()}
					{/if}
				</Button>
			</div>
		{/if}
	</Card.Content>
</Card.Root>
