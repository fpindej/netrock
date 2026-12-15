<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { Input } from '#lib/components/ui/input/index.ts';
	import { Label } from '#lib/components/ui/label/index.ts';
	import { FieldError } from '#lib/components/common/index.ts';
	import { Info, Loader2 } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import { createCooldown, createFieldShakes } from '#lib/state/index.ts';
	import { buildCreateRoleBody } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import { roleAuthorityErrorMessages } from './role-errors';

	interface Props {
		open: boolean;
	}

	let { open = $bindable() }: Props = $props();

	let name = $state('');
	let description = $state('');
	let isCreating = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const cooldown = createCooldown();
	const fieldShakes = createFieldShakes();

	function resetForm() {
		name = '';
		description = '';
		fieldErrors = {};
	}

	async function handleCreate(e: Event) {
		e.preventDefault();
		if (!name.trim()) return;
		isCreating = true;
		fieldErrors = {};

		// No rank: every new role starts in No authority and is placed afterwards with Move.
		const { response, error } = await browserClient.POST('/api/v1/admin/roles', {
			body: buildCreateRoleBody({ name, description })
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
				messagesByCode: roleAuthorityErrorMessages,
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
						bind:value={name}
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
						bind:value={description}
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
				<Button variant="outline" type="button" onclick={() => (open = false)}>
					{m.common_cancel()}
				</Button>
				<Button type="submit" disabled={!name.trim() || isCreating || cooldown.active}>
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
