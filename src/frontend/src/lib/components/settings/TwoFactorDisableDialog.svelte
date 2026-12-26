<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { FieldError } from '#lib/components/common';
	import * as m from '#lib/paraglide/messages';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { createFieldShakes, createCooldown } from '#lib/state';
	import { Loader2 } from '@lucide/svelte';

	interface Props {
		open: boolean;
		onDisabled: () => void;
	}

	let { open = $bindable(), onDisabled }: Props = $props();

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
			const { response, error: apiError } = await browserClient.POST(
				'/api/auth/two-factor/disable',
				{
					body: { password }
				}
			);

			if (response.ok) {
				open = false;
				toast.success(m.settings_twoFactor_disableSuccess());
				onDisabled();
			} else {
				handleMutationError(response, apiError, {
					cooldown,
					fallback: m.settings_twoFactor_disableError(),
					onValidationError(errors) {
						fieldErrors = errors;
						fieldShakes.triggerFields(Object.keys(errors));
					},
					onError() {
						generalError = getErrorMessage(apiError, m.settings_twoFactor_disableError());
						fieldShakes.trigger('password');
					}
				});
			}
		} catch {
			toast.error(m.settings_twoFactor_disableError());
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
			<Dialog.Title class="px-6 sm:ps-0">{m.settings_twoFactor_disableTitle()}</Dialog.Title>
			<Dialog.Description>
				{m.settings_twoFactor_disableDescription()}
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
					<Label for="disableTwoFactorPassword">{m.settings_twoFactor_password()}</Label>
					<Input
						id="disableTwoFactorPassword"
						type="password"
						autocomplete="current-password"
						bind:value={password}
						placeholder={m.settings_twoFactor_passwordPlaceholder()}
						aria-invalid={!!fieldErrors.password || !!generalError}
						aria-describedby={fieldErrors.password || generalError
							? 'disableTwoFactorPasswordError'
							: undefined}
						class={fieldShakes.class('password')}
						disabled={isLoading}
					/>
					<FieldError
						id="disableTwoFactorPasswordError"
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
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if isLoading}
							<Loader2 class="me-2 h-4 w-4 animate-spin" />
						{/if}
						{m.settings_twoFactor_disableConfirm()}
					{/if}
				</Button>
			</Dialog.Footer>
		</form>
	</Dialog.Content>
</Dialog.Root>
