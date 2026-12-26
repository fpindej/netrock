<script lang="ts">
	import { FieldError, ReadOnlyNotice, RestoredEditsNotice } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { Loader2, Save } from '@lucide/svelte';
	import { runAccessAction } from './access-action';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { createFieldShakes } from '#lib/state';
	import type { Cooldown } from '#lib/state';
	import { buildUpdateRoleBody } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		roleId: string;
		name: string;
		description: string;
		isSystem: boolean;
		canEditName: boolean;
		canEditDescription: boolean;
		/** Explains why some or all fields are read-only; hidden when absent. */
		notice?: string;
		cooldown: Cooldown;
		/** Whether the fields show edits restored after an outage. */
		restored?: boolean;
		onSaved?: (submitted: { name: string; description: string }) => void;
		onDiscard?: () => void;
	}

	let {
		roleId,
		name = $bindable(),
		description = $bindable(),
		isSystem,
		canEditName,
		canEditDescription,
		notice,
		cooldown,
		restored = false,
		onSaved,
		onDiscard
	}: Props = $props();

	let isSaving = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const fieldShakes = createFieldShakes();

	async function saveRole() {
		fieldErrors = {};
		const submitted = { name, description };
		const succeeded = await runAccessAction(
			() =>
				browserClient.PUT('/api/v1/admin/roles/{id}', {
					params: { path: { id: roleId } },
					body: buildUpdateRoleBody({ ...submitted, canEditName })
				}),
			{
				setBusy: (busy) => (isSaving = busy),
				cooldown,
				fallback: m.admin_roles_updateError(),
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			}
		);
		if (!succeeded) return;
		onSaved?.(submitted);
		toast.success(m.admin_roles_updateSuccess());
		await refreshAll();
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
		{#if restored && onDiscard}
			<RestoredEditsNotice {onDiscard} />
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
		{#if canEditDescription}
			<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
				<Button
					class="min-h-11 w-full sm:w-auto"
					disabled={isSaving || cooldown.active}
					onclick={saveRole}
				>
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
