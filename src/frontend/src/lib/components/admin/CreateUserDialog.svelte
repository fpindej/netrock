<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { FieldError } from '#lib/components/common';
	import { Loader2 } from '@lucide/svelte';
	import { runAccessAction } from './access-action';
	import { browserClient } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { refreshAll } from '$app/navigation';
	import { createCooldown, createFieldShakes, createFormRecovery } from '#lib/state';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		open: boolean;
		/** The signed-in user, who owns the unsaved input. */
		userId: string;
		onCreated?: () => void;
	}

	let { open = $bindable(), userId, onCreated }: Props = $props();

	const emptyValues = { email: '', firstName: '', lastName: '' };
	const recovery = createFormRecovery('user-invite', emptyValues);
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
		if (isCreating || cooldown.active || !values.email.trim()) return;
		fieldErrors = {};

		const succeeded = await runAccessAction(
			() =>
				browserClient.POST('/api/v1/admin/users', {
					body: {
						email: values.email.trim(),
						firstName: values.firstName.trim() || null,
						lastName: values.lastName.trim() || null
					}
				}),
			{
				setBusy: (busy) => (isCreating = busy),
				cooldown,
				fallback: m.admin_users_inviteError(),
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				}
			}
		);
		if (!succeeded) return;
		toast.success(m.admin_users_inviteSuccess());
		resetForm();
		open = false;
		onCreated?.();
		await refreshAll();
	}
</script>

<Dialog.Root bind:open onOpenChange={(isOpen) => !isOpen && resetForm()}>
	<Dialog.Content>
		<Dialog.Header>
			<Dialog.Title>{m.admin_users_inviteUser()}</Dialog.Title>
			<Dialog.Description>{m.admin_users_inviteDescription()}</Dialog.Description>
		</Dialog.Header>
		<form onsubmit={handleCreate}>
			<div class="space-y-4 py-4">
				<div>
					<Label for="user-email">{m.admin_users_inviteEmail()}</Label>
					<Input
						id="user-email"
						type="email"
						bind:value={values.email}
						placeholder={m.admin_users_inviteEmailPlaceholder()}
						maxlength={256}
						class={fieldShakes.class('email')}
						aria-invalid={!!fieldErrors.email}
						aria-describedby={fieldErrors.email ? 'user-email-error' : undefined}
					/>
					<FieldError id="user-email-error" message={fieldErrors.email} class="mt-1" />
				</div>
				<div>
					<Label for="user-firstName">{m.admin_users_inviteFirstName()}</Label>
					<Input
						id="user-firstName"
						bind:value={values.firstName}
						placeholder={m.admin_users_inviteFirstNamePlaceholder()}
						maxlength={100}
						class={fieldShakes.class('firstName')}
						aria-invalid={!!fieldErrors.firstName}
						aria-describedby={fieldErrors.firstName ? 'user-firstName-error' : undefined}
					/>
					<FieldError id="user-firstName-error" message={fieldErrors.firstName} class="mt-1" />
				</div>
				<div>
					<Label for="user-lastName">{m.admin_users_inviteLastName()}</Label>
					<Input
						id="user-lastName"
						bind:value={values.lastName}
						placeholder={m.admin_users_inviteLastNamePlaceholder()}
						maxlength={100}
						class={fieldShakes.class('lastName')}
						aria-invalid={!!fieldErrors.lastName}
						aria-describedby={fieldErrors.lastName ? 'user-lastName-error' : undefined}
					/>
					<FieldError id="user-lastName-error" message={fieldErrors.lastName} class="mt-1" />
				</div>
			</div>
			<Dialog.Footer class="flex-col-reverse sm:flex-row">
				<Button class="min-h-11" variant="outline" type="button" onclick={cancel}>
					{m.common_cancel()}
				</Button>
				<Button
					class="min-h-11"
					type="submit"
					disabled={!values.email.trim() || isCreating || cooldown.active}
				>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if isCreating}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{/if}
						{m.admin_users_inviteUser()}
					{/if}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
