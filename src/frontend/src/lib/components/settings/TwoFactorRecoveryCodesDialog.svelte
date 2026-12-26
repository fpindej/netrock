<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { FieldError } from '#lib/components/common';
	import RecoveryCodesPanel, { RECOVERY_CODES_DIALOG_CLASS } from './RecoveryCodesPanel.svelte';
	import * as m from '#lib/paraglide/messages';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { createFieldShakes, createCooldown, createRecoveryCodes } from '#lib/state';
	import { cn } from '#lib/utils';
	import { Loader2 } from '@lucide/svelte';

	interface Props {
		open: boolean;
	}

	let { open = $bindable() }: Props = $props();

	let password = $state('');
	let isLoading = $state(false);
	let fieldErrors = $state<Record<string, string>>({});
	let generalError = $state('');
	const fieldShakes = createFieldShakes();
	const recovery = createRecoveryCodes();
	const cooldown = createCooldown();

	// Also while the request runs: the server may already have replaced the old codes
	let locked = $derived(isLoading || recovery.visible);

	$effect(() => {
		if (!open) {
			password = '';
			fieldErrors = {};
			generalError = '';
			recovery.clear();
		}
	});

	async function handleSubmit() {
		if (locked || !password || cooldown.active) return;
		fieldErrors = {};
		generalError = '';
		isLoading = true;

		try {
			const {
				response,
				data,
				error: apiError
			} = await browserClient.POST('/api/auth/two-factor/recovery-codes', {
				body: { password }
			});

			if (response.ok && data) {
				password = '';
				recovery.show(data.recoveryCodes);
			} else {
				handleMutationError(response, apiError, {
					cooldown,
					fallback: m.settings_twoFactor_regenerateError(),
					onValidationError(errors) {
						fieldErrors = errors;
						fieldShakes.triggerFields(Object.keys(errors));
					},
					onError() {
						generalError = getErrorMessage(apiError, m.settings_twoFactor_regenerateError());
						fieldShakes.trigger('password');
					}
				});
			}
		} catch {
			toast.error(m.settings_twoFactor_regenerateError());
		} finally {
			isLoading = false;
		}
	}
</script>

<Dialog.Root bind:open>
	<Dialog.Content
		class={cn(
			'max-h-[calc(100dvh-2rem)] overflow-x-hidden overflow-y-auto wrap-anywhere sm:max-w-md',
			recovery.visible && RECOVERY_CODES_DIALOG_CLASS
		)}
		escapeKeydownBehavior={locked ? 'ignore' : 'close'}
		interactOutsideBehavior={locked ? 'ignore' : 'close'}
		showCloseButton={!locked}
	>
		<Dialog.Header>
			<Dialog.Title class={recovery.visible ? undefined : 'px-6 sm:ps-0'}>
				{recovery.visible
					? m.settings_twoFactor_recoveryCodesTitle()
					: m.settings_twoFactor_regenerateTitle()}
			</Dialog.Title>
			<Dialog.Description class={recovery.visible ? 'landscape-short:sr-only' : undefined}>
				{recovery.visible
					? m.settings_twoFactor_recoveryCodesDescription()
					: m.settings_twoFactor_regenerateDescription()}
			</Dialog.Description>
		</Dialog.Header>

		{#if !recovery.visible}
			<form
				onsubmit={(e) => {
					e.preventDefault();
					handleSubmit();
				}}
			>
				<div class="grid gap-4 py-4">
					<div class="grid gap-2">
						<Label for="regenerateCodesPassword">{m.settings_twoFactor_password()}</Label>
						<Input
							id="regenerateCodesPassword"
							type="password"
							autocomplete="current-password"
							bind:value={password}
							placeholder={m.settings_twoFactor_passwordPlaceholder()}
							aria-invalid={!!fieldErrors.password || !!generalError}
							aria-describedby={fieldErrors.password || generalError
								? 'regenerateCodesPasswordError'
								: undefined}
							class={fieldShakes.class('password')}
							disabled={isLoading}
						/>
						<FieldError
							id="regenerateCodesPasswordError"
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
					<Button type="submit" disabled={isLoading || !password || cooldown.active}>
						{#if cooldown.active}
							{m.common_waitSeconds({ seconds: cooldown.remaining })}
						{:else}
							{#if isLoading}
								<Loader2 class="me-2 h-4 w-4 animate-spin" />
							{/if}
							{m.settings_twoFactor_regenerateConfirm()}
						{/if}
					</Button>
				</Dialog.Footer>
			</form>
		{:else}
			<RecoveryCodesPanel {recovery} onDone={() => (open = false)} />
		{/if}
	</Dialog.Content>
</Dialog.Root>
