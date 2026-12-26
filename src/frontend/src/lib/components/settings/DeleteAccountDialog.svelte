<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { FieldError } from '#lib/components/common';
	import * as m from '#lib/paraglide/messages';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { goto } from '$app/navigation';
	import { routes } from '#lib/config';
	import { resolve } from '$app/paths';
	import { createFieldShakes, createCooldown } from '#lib/state';
	import { clearAllFormEdits } from '#lib/utils';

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

	$effect(() => {
		if (!open) {
			password = '';
			fieldErrors = {};
			generalError = '';
		}
	});

	async function handleSubmit() {
		if (isLoading || !password || cooldown.active) return;
		fieldErrors = {};
		generalError = '';
		isLoading = true;

		try {
			const { response, error: apiError } = await browserClient.DELETE('/api/users/me', {
				body: { password }
			});

			if (response.ok) {
				clearAllFormEdits();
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

<Dialog.Root bind:open>
	<Dialog.Content
		class="max-h-[90dvh] overflow-x-hidden overflow-y-auto wrap-anywhere sm:max-w-md"
		escapeKeydownBehavior={isLoading ? 'ignore' : 'close'}
		interactOutsideBehavior={isLoading ? 'ignore' : 'close'}
		showCloseButton={!isLoading}
	>
		<Dialog.Header>
			<Dialog.Title class="px-6 sm:ps-0">{m.settings_deleteAccount_dialogTitle()}</Dialog.Title>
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
			<Dialog.Footer
				class="flex-col-reverse gap-2 sm:flex-row [&_button]:h-auto [&_button]:min-h-11 [&_button]:whitespace-normal"
			>
				<Dialog.Close>
					{#snippet child({ props })}
						<Button {...props} type="button" variant="outline" disabled={isLoading}>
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
