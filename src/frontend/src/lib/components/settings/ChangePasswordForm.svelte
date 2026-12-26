<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { PasswordRequirements } from '#lib/components/auth';
	import { FieldError } from '#lib/components/common';
	import { newPasswordSchema, localizePasswordErrors } from '#lib/schemas/auth.ts';
	import * as m from '#lib/paraglide/messages';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { createFieldShakes, createCooldown } from '#lib/state';
	import { clearAllFormEdits } from '#lib/utils';

	// Form state
	let currentPassword = $state('');
	let newPassword = $state('');
	let confirmPassword = $state('');
	let isLoading = $state(false);
	let newPasswordInput = $state<HTMLInputElement | null>(null);

	// Field-level errors from backend validation or client-side checks
	let fieldErrors = $state<Record<string, string>>({});

	// Field-level shake animation for error feedback
	const fieldShakes = createFieldShakes();
	const cooldown = createCooldown();

	async function handleSubmit(e: Event) {
		e.preventDefault();
		if (isLoading || cooldown.active) return;
		fieldErrors = {};

		if (!newPasswordSchema.safeParse(newPassword).success) {
			fieldErrors.newPassword = m.auth_passwordRequirements_unmet();
		} else if (newPassword === currentPassword) {
			fieldErrors.newPassword = m.settings_changePassword_mustDiffer();
		}

		if (fieldErrors.newPassword) {
			fieldShakes.triggerFields(['newPassword']);
			newPasswordInput?.focus();
			return;
		}

		if (newPassword !== confirmPassword) {
			fieldErrors = { confirmPassword: m.settings_changePassword_mismatch() };
			fieldShakes.triggerFields(['confirmPassword']);
			return;
		}

		isLoading = true;
		try {
			const { response, error: apiError } = await browserClient.POST('/api/auth/password/change', {
				body: { currentPassword, newPassword }
			});

			if (response.ok) {
				// Hard navigation clears all client-side state (cached JWT, SvelteKit
				// load data). The backend already revoked all refresh tokens - the
				// first SSR load will fail to authenticate and show the login page.
				currentPassword = '';
				newPassword = '';
				confirmPassword = '';
				clearAllFormEdits();
				window.location.href = `${resolve(routes.login)}?reason=password_changed`;
			} else {
				handleMutationError(response, apiError, {
					cooldown,
					fallback: m.settings_changePassword_error(),
					onValidationError(errors) {
						fieldErrors = localizePasswordErrors(errors);
						fieldShakes.triggerFields(Object.keys(errors));
						toast.error(m.settings_changePassword_error());
					},
					onError() {
						const description = getErrorMessage(apiError, '');
						toast.error(
							m.settings_changePassword_error(),
							description ? { description } : undefined
						);
					}
				});
			}
		} catch {
			toast.error(m.settings_changePassword_error());
		} finally {
			isLoading = false;
		}
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.settings_changePassword_title()}</Card.Title>
		<Card.Description>{m.settings_changePassword_description()}</Card.Description>
	</Card.Header>
	<Card.Content class="@container">
		<form onsubmit={handleSubmit}>
			<!-- Fields keep a password-sized width; the notice and button row span the card. -->
			<div class="grid grid-cols-1 gap-4">
				<div class="grid w-full max-w-md gap-2">
					<Label for="currentPassword">{m.settings_changePassword_currentPassword()}</Label>
					<Input
						id="currentPassword"
						type="password"
						autocomplete="current-password"
						bind:value={currentPassword}
						oninput={() => {
							delete fieldErrors.currentPassword;
							delete fieldErrors.newPassword;
						}}
						required
						class={fieldShakes.class('currentPassword')}
						aria-invalid={!!fieldErrors.currentPassword}
						aria-describedby={fieldErrors.currentPassword ? 'currentPassword-error' : undefined}
					/>
					<FieldError id="currentPassword-error" message={fieldErrors.currentPassword} />
				</div>

				<div class="grid w-full max-w-md gap-2">
					<Label for="newPassword">{m.settings_changePassword_newPassword()}</Label>
					<Input
						id="newPassword"
						type="password"
						autocomplete="new-password"
						bind:value={newPassword}
						required
						bind:ref={newPasswordInput}
						oninput={() => delete fieldErrors.newPassword}
						class={fieldShakes.class('newPassword')}
						aria-invalid={!!fieldErrors.newPassword}
						aria-describedby={fieldErrors.newPassword
							? 'newPassword-requirements newPassword-error'
							: 'newPassword-requirements'}
					/>
					<PasswordRequirements id="newPassword-requirements" password={newPassword} />
					<FieldError id="newPassword-error" message={fieldErrors.newPassword} />
				</div>

				<div class="grid w-full max-w-md gap-2">
					<Label for="confirmPassword">{m.settings_changePassword_confirmPassword()}</Label>
					<Input
						id="confirmPassword"
						type="password"
						autocomplete="new-password"
						bind:value={confirmPassword}
						required
						class={fieldShakes.class('confirmPassword')}
						aria-invalid={!!fieldErrors.confirmPassword}
						aria-describedby={fieldErrors.confirmPassword ? 'confirmPassword-error' : undefined}
					/>
					<FieldError id="confirmPassword-error" message={fieldErrors.confirmPassword} />
				</div>

				<p id="changePassword-signOutNotice" class="text-sm text-muted-foreground">
					{m.settings_changePassword_signOutNotice()}
				</p>

				<div class="flex flex-col gap-2 @md:flex-row @md:justify-end">
					<Button
						type="submit"
						class="h-auto min-h-11 w-full whitespace-normal @md:w-auto"
						disabled={isLoading || cooldown.active}
						aria-describedby="changePassword-signOutNotice"
					>
						{#if cooldown.active}
							{m.common_waitSeconds({ seconds: cooldown.remaining })}
						{:else}
							{isLoading
								? m.settings_changePassword_submitting()
								: m.settings_changePassword_submit()}
						{/if}
					</Button>
				</div>
			</div>
		</form>
	</Card.Content>
</Card.Root>
