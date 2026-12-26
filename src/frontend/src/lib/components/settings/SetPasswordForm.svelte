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
	import { createFieldShakes, createCooldown } from '#lib/state';

	interface Props {
		onPasswordSet: () => void;
	}

	let { onPasswordSet }: Props = $props();

	let newPassword = $state('');
	let confirmPassword = $state('');
	let isLoading = $state(false);
	let newPasswordInput = $state<HTMLInputElement | null>(null);

	let fieldErrors = $state<Record<string, string>>({});
	const fieldShakes = createFieldShakes();
	const cooldown = createCooldown();

	async function handleSubmit(e: Event) {
		e.preventDefault();
		if (isLoading || cooldown.active) return;
		fieldErrors = {};

		if (!newPasswordSchema.safeParse(newPassword).success) {
			fieldErrors = { newPassword: m.auth_passwordRequirements_unmet() };
			fieldShakes.triggerFields(['newPassword']);
			newPasswordInput?.focus();
			return;
		}

		if (newPassword !== confirmPassword) {
			fieldErrors = { confirmPassword: m.settings_setPassword_mismatch() };
			fieldShakes.triggerFields(['confirmPassword']);
			return;
		}

		isLoading = true;
		try {
			const { response, error: apiError } = await browserClient.POST(
				'/api/auth/external/set-password',
				{
					body: { newPassword }
				}
			);

			if (response.ok) {
				newPassword = '';
				confirmPassword = '';
				toast.success(m.settings_setPassword_success());
				onPasswordSet();
			} else {
				handleMutationError(response, apiError, {
					cooldown,
					fallback: m.settings_setPassword_error(),
					onValidationError(errors) {
						fieldErrors = localizePasswordErrors(errors);
						fieldShakes.triggerFields(Object.keys(errors));
						toast.error(m.settings_setPassword_error());
					},
					onError() {
						const description = getErrorMessage(apiError, '');
						toast.error(m.settings_setPassword_error(), description ? { description } : undefined);
					}
				});
			}
		} catch {
			toast.error(m.settings_setPassword_error());
		} finally {
			isLoading = false;
		}
	}
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.settings_setPassword_title()}</Card.Title>
		<Card.Description>{m.settings_setPassword_description()}</Card.Description>
	</Card.Header>
	<Card.Content class="@container">
		<form onsubmit={handleSubmit}>
			<div class="grid grid-cols-1 gap-4">
				<div class="grid w-full max-w-md gap-2">
					<Label for="newPassword">{m.settings_setPassword_newPassword()}</Label>
					<Input
						id="newPassword"
						type="password"
						autocomplete="new-password"
						bind:value={newPassword}
						required
						bind:ref={newPasswordInput}
						oninput={() => delete fieldErrors.newPassword}
						class={['scroll-mt-32', fieldShakes.class('newPassword')]}
						aria-invalid={!!fieldErrors.newPassword}
						aria-describedby={fieldErrors.newPassword
							? 'newPassword-requirements newPassword-error'
							: 'newPassword-requirements'}
					/>
					<PasswordRequirements id="newPassword-requirements" password={newPassword} />
					<FieldError id="newPassword-error" message={fieldErrors.newPassword} />
				</div>

				<div class="grid w-full max-w-md gap-2">
					<Label for="confirmPassword">{m.settings_setPassword_confirmPassword()}</Label>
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

				<div class="flex flex-col gap-2 @md:flex-row @md:justify-end">
					<Button
						type="submit"
						class="h-auto min-h-11 w-full whitespace-normal @md:w-auto"
						disabled={isLoading || cooldown.active}
					>
						{#if cooldown.active}
							{m.common_waitSeconds({ seconds: cooldown.remaining })}
						{:else}
							{isLoading ? m.settings_setPassword_submitting() : m.settings_setPassword_submit()}
						{/if}
					</Button>
				</div>
			</div>
		</form>
	</Card.Content>
</Card.Root>
