<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { FieldError } from '#lib/components/common';
	import { Info, Loader2 } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { createCooldown, createFieldShakes, createFormRecovery } from '#lib/state';
	import { buildCreateRoleBody } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		open: boolean;
		/** The signed-in user, who owns the unsaved input. */
		userId: string;
	}

	let { open = $bindable(), userId }: Props = $props();

	const emptyValues = { name: '', description: '' };
	const recovery = createFormRecovery('role-create', emptyValues);
	const values = recovery.values;
	let isCreating = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const cooldown = createCooldown();
	const fieldShakes = createFieldShakes();

	// Reopens on input that an outage interrupted; closing the dialog discards it.
	$effect(() => {
		if (recovery.sync({ userId }, emptyValues)) open = true;
	});
	$effect(() => recovery.persist());

	function resetForm() {
		recovery.discard();
		fieldErrors = {};
	}

	function cancel() {
		resetForm();
		open = false;
	}

	async function handleCreate(e: Event) {
		e.preventDefault();
		if (!values.name.trim()) return;
		isCreating = true;
		fieldErrors = {};

		// No rank: every new role starts in No authority and is placed afterwards with Move.
		const { response, error } = await browserClient.POST('/api/v1/admin/roles', {
			body: buildCreateRoleBody(values)
		});

		isCreating = false;

		if (response.ok) {
			toast.success(m.admin_roles_createSuccess());
			resetForm();
			open = false;
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_roles_createError(),
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			});
		}
	}
</script>

<Dialog.Root bind:open onOpenChange={(isOpen) => !isOpen && resetForm()}>
	<Dialog.Content>
		<Dialog.Header>
			<Dialog.Title>{m.admin_roles_createRole()}</Dialog.Title>
			<Dialog.Description>{m.admin_roles_createRoleDescription()}</Dialog.Description>
		</Dialog.Header>
		<form onsubmit={handleCreate}>
			<div class="space-y-4 py-4">
				<div>
					<Label for="role-name">{m.admin_roles_name()}</Label>
					<Input
						id="role-name"
						bind:value={values.name}
						placeholder={m.admin_roles_namePlaceholder()}
						maxlength={50}
						class={fieldShakes.class('name')}
						aria-invalid={!!fieldErrors.name}
						aria-describedby={fieldErrors.name ? 'role-name-error' : undefined}
					/>
					<FieldError id="role-name-error" message={fieldErrors.name} class="mt-1" />
				</div>
				<div>
					<Label for="role-description">{m.admin_roles_descriptionLabel()}</Label>
					<Input
						id="role-description"
						bind:value={values.description}
						placeholder={m.admin_roles_descriptionPlaceholder()}
						maxlength={200}
						class={fieldShakes.class('description')}
						aria-invalid={!!fieldErrors.description}
						aria-describedby={fieldErrors.description ? 'role-description-error' : undefined}
					/>
					<FieldError id="role-description-error" message={fieldErrors.description} class="mt-1" />
				</div>
				<p class="flex items-start gap-2 text-sm text-muted-foreground">
					<Info class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
					{m.admin_roles_createStartsInNoAuthority()}
				</p>
			</div>
			<Dialog.Footer class="flex-col-reverse sm:flex-row">
				<Button variant="outline" type="button" onclick={cancel}>
					{m.common_cancel()}
				</Button>
				<Button type="submit" disabled={!values.name.trim() || isCreating || cooldown.active}>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if isCreating}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{/if}
						{m.admin_roles_createRole()}
					{/if}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
