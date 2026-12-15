<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog/index.ts';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { Input } from '#lib/components/ui/input/index.ts';
	import { Label } from '#lib/components/ui/label/index.ts';
	import { FieldError } from '#lib/components/common/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import { goto } from '$app/navigation';
	import { routes } from '#lib/config/index.ts';
	import { resolve } from '$app/paths';
	import { createFieldShakes, createCooldown } from '#lib/state/index.ts';

	interface Props {
		open: boolean;
	}

	let { open = $bindable() }: Props = $props();

	let password = $state('');
	let isLoading = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	let generalError = $state('');
	const fieldShakes = createFieldShakes();
	const cooldown = createCooldown();

	function handleOpenChange(isOpen: boolean) {
		if (isOpen) {
			password = '';
			fieldErrors = {};
			generalError = '';
		}
	}

	async function handleSubmit() {
		fieldErrors = {};
		generalError = '';
		isLoading = true;

		try {
			const { response, error: apiError } = await browserClient.DELETE('/api/users/me', {
				body: { password }
			});

			if (response.ok) {
				open = false;
				toast.success(m.settings_deleteAccount_success());
				await goto(resolve(routes.login));
				return;
			}

			handleMutationError(response, apiError, {
				cooldown,
				fallback: m.settings_deleteAccount_error(),
				onValidationError(errors) {
					fieldErrors = errors;
					fieldShakes.triggerFields(Object.keys(errors));
				},
				onError() {
					generalError = getErrorMessage(apiError, m.settings_deleteAccount_error());
					fieldShakes.trigger('password');
				}
			});
		} catch {
			toast.error(m.settings_deleteAccount_error());
		} finally {
			isLoading = false;
		}
	}
</script>

<Dialog.Root bind:open onOpenChange={handleOpenChange}>
	<Dialog.Content class="sm:max-w-md">
		<Dialog.Header>
			<Dialog.Title>{m.settings_deleteAccount_dialogTitle()}</Dialog.Title>
			<Dialog.Description>
				{m.settings_deleteAccount_dialogDescription()}
			</Dialog.Description>
		</Dialog.Header>
		<form
			onsubmit={(e) => {
				e.preventDefault();
				handleSubmit();
			}}
		>
			<div class="grid gap-4 py-4">
				<div class="grid gap-2">
					<Label for="deleteAccountPassword">{m.settings_deleteAccount_password()}</Label>
					<Input
						id="deleteAccountPassword"
						type="password"
						autocomplete="current-password"
						bind:value={password}
						placeholder={m.settings_deleteAccount_passwordPlaceholder()}
						aria-invalid={!!fieldErrors.password || !!generalError}
						aria-describedby={fieldErrors.password || generalError
							? 'deleteAccountPasswordError'
							: undefined}
						class={fieldShakes.class('password')}
						disabled={isLoading}
					/>
					<FieldError
						id="deleteAccountPasswordError"
						message={fieldErrors.password || generalError}
					/>
				</div>
			</div>
			<Dialog.Footer class="flex-col-reverse gap-2 sm:flex-row">
				<Dialog.Close>
					{#snippet child({ props })}
						<Button {...props} variant="outline" disabled={isLoading}>
							{m.common_cancel()}
						</Button>
					{/snippet}
				</Dialog.Close>
				<Button
					type="submit"
					variant="destructive"
					disabled={isLoading || !password || cooldown.active}
				>
					{cooldown.active
						? m.common_waitSeconds({ seconds: cooldown.remaining })
						: m.settings_deleteAccount_confirm()}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
