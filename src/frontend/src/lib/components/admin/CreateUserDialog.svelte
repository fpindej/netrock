<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { Input } from '#lib/components/ui/input/index.ts';
	import { Label } from '#lib/components/ui/label/index.ts';
	import { FieldError } from '#lib/components/common/index.ts';
	import { Loader2 } from '@lucide/svelte';
	import { browserClient, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { refreshAll } from '$app/navigation';
	import { createCooldown, createFieldShakes } from '#lib/state/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		open: boolean;
	}

	let { open = $bindable() }: Props = $props();

	let email = $state('');
	let firstName = $state('');
	let lastName = $state('');
	let isCreating = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	const cooldown = createCooldown();
	const fieldShakes = createFieldShakes();

	function resetForm() {
		email = '';
		firstName = '';
		lastName = '';
		fieldErrors = {};
	}

	async function handleCreate(e: Event) {
		e.preventDefault();
		if (!email.trim()) return;
		isCreating = true;
		fieldErrors = {};

		const { response, error } = await browserClient.POST('/api/v1/admin/users', {
			body: {
				email: email.trim(),
				firstName: firstName.trim() || null,
				lastName: lastName.trim() || null
			}
		});

		isCreating = false;

		if (response.ok) {
			toast.success(m.admin_users_inviteSuccess());
			resetForm();
			open = false;
			await refreshAll();
		} else {
			handleMutationError(response, error, {
				cooldown,
				fallback: m.admin_users_inviteError(),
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
						bind:value={email}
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
						bind:value={firstName}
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
						bind:value={lastName}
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
				<Button variant="outline" type="button" onclick={() => (open = false)}>
					{m.common_cancel()}
				</Button>
				<Button type="submit" disabled={!email.trim() || isCreating || cooldown.active}>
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
