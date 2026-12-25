<script lang="ts">
	import { browserClient, createApiClient } from '#lib/api';
	import { clearAllFormEdits, cn } from '#lib/utils';
	import { createFieldShakes, createCooldown } from '#lib/state';
	import { refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import * as Alert from '#lib/components/ui/alert';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { FieldError, IconCircle } from '#lib/components/common';
	import { Label } from '#lib/components/ui/label';
	import * as m from '#lib/paraglide/messages';
	import { Check, CircleAlert, TriangleAlert } from '@lucide/svelte';
	import { AuthShell, PasswordRequirements } from '#lib/components/auth';
	import { newPasswordSchema, localizePasswordErrors } from '#lib/schemas/auth.ts';
	import type { User } from '#lib/types';
	import { runResetPassword } from './reset-password';

	interface Props {
		token: string;
		invited?: boolean;
		user?: User | null;
	}

	let { token, invited = false, user = null }: Props = $props();

	let newPassword = $state('');
	let confirmPassword = $state('');
	let isLoading = $state(false);
	let newPasswordInput = $state<HTMLInputElement | null>(null);
	let isSuccess = $state(false);
	let isLinkInvalid = $state(false);
	let submitError = $state('');
	let fieldErrors = $state<Record<string, string>>({});
	const fieldShakes = createFieldShakes();
	const cooldown = createCooldown();
	// Not browserClient: its backend monitor swaps the page for the 503 screen, losing the input.
	const resetClient = createApiClient();

	let isSigningOut = $state(false);
	let isMissingParams = $derived(!token);

	async function signOutAndContinue() {
		clearAllFormEdits();
		isSigningOut = true;
		try {
			await browserClient.POST('/api/auth/logout');
		} catch {
			// Tokens may already be expired - that's fine
		}
		await refreshAll();
		isSigningOut = false;
	}

	async function submit(e: Event) {
		e.preventDefault();
		if (isLoading || cooldown.active) return;

		fieldErrors = {};
		submitError = '';

		if (!newPasswordSchema.safeParse(newPassword).success) {
			fieldErrors = { newPassword: m.auth_passwordRequirements_unmet() };
			fieldShakes.triggerFields(['newPassword']);
			newPasswordInput?.focus();
			return;
		}

		if (newPassword !== confirmPassword) {
			fieldErrors = { confirmPassword: m.auth_resetPassword_mismatch() };
			fieldShakes.triggerFields(['confirmPassword']);
			return;
		}

		isLoading = true;
		const outcome = await runResetPassword(
			() => resetClient.POST('/api/auth/password/reset', { body: { token, newPassword } }),
			{
				cooldown,
				fallback: invited ? m.auth_setPassword_error() : m.auth_resetPassword_error(),
				onValidationError(errors) {
					fieldErrors = localizePasswordErrors(errors);
					fieldShakes.triggerFields(Object.keys(errors));
				}
			}
		);
		isLoading = false;

		if (outcome === 'success') {
			isSuccess = true;
		} else if (outcome === 'invalidLink') {
			isLinkInvalid = true;
		} else if (outcome === 'passwordPolicy') {
			fieldErrors = { newPassword: m.auth_passwordRequirements_unmet() };
			fieldShakes.triggerFields(['newPassword']);
			newPasswordInput?.focus();
		} else if (outcome === 'retryable') {
			submitError = invited
				? m.auth_setPassword_retryableError()
				: m.auth_resetPassword_retryableError();
		}
	}
</script>

<AuthShell>
	{#if user}
		<div class="flex flex-col items-center gap-4 py-4">
			<IconCircle icon={TriangleAlert} variant="warning" />
			<div class="flex flex-col items-center gap-2 text-center">
				<h1 class="text-2xl font-bold tracking-tight">
					{m.auth_resetPassword_alreadySignedInTitle()}
				</h1>
				<p class="text-sm text-balance text-muted-foreground">
					{invited
						? m.auth_resetPassword_alreadySignedInInvitedDescription({
								email: user.email
							})
						: m.auth_resetPassword_alreadySignedInDescription({
								email: user.email
							})}
				</p>
			</div>
			<div class="flex w-full flex-col gap-2">
				<Button class="w-full" disabled={isSigningOut} onclick={signOutAndContinue}>
					{isSigningOut
						? m.auth_resetPassword_signingOut()
						: m.auth_resetPassword_signOutAndContinue()}
				</Button>
				<Button href={resolve(routes.dashboard)} variant="outline" class="min-h-11 w-full">
					{m.auth_resetPassword_goToDashboard()}
				</Button>
			</div>
		</div>
	{:else if isMissingParams}
		<div class="flex flex-col items-center gap-4 py-4">
			<IconCircle icon={CircleAlert} variant="error" />
			<div class="flex flex-col items-center gap-2 text-center">
				<h1 class="text-2xl font-bold tracking-tight">
					{m.auth_resetPassword_invalidLink()}
				</h1>
				<p class="text-sm text-balance text-muted-foreground">
					{m.auth_resetPassword_invalidLinkDescription()}
				</p>
			</div>
			<a
				href={resolve(routes.forgotPassword)}
				class="inline-flex min-h-11 items-center text-sm font-medium text-primary hover:underline"
			>
				{m.auth_resetPassword_requestNew()}
			</a>
		</div>
	{:else if isLinkInvalid}
		<div class="flex flex-col items-center gap-4 py-4">
			<IconCircle icon={CircleAlert} variant="error" />
			<div class="flex flex-col items-center gap-2 text-center">
				<h1 class="text-2xl font-bold tracking-tight">
					{m.auth_resetPassword_errorTitle()}
				</h1>
				<p class="text-sm text-balance text-muted-foreground">
					{invited
						? m.auth_setPassword_invalidLinkDescription()
						: m.auth_resetPassword_invalidLinkDescription()}
				</p>
			</div>
			<div class="text-center text-sm">
				{#if invited}
					<p class="text-muted-foreground">
						{m.auth_resetPassword_errorContactAdmin()}
					</p>
				{:else}
					<a
						href={resolve(routes.forgotPassword)}
						class="inline-flex min-h-11 items-center font-medium text-primary hover:underline"
					>
						{m.auth_resetPassword_requestNew()}
					</a>
				{/if}
			</div>
		</div>
	{:else if !isSuccess}
		<div class="flex flex-col gap-6">
			<div class="flex flex-col items-center gap-2 text-center">
				<h1 class="text-2xl font-bold tracking-tight">
					{invited ? m.auth_setPassword_title() : m.auth_resetPassword_title()}
				</h1>
				<p class="text-sm text-balance text-muted-foreground">
					{invited ? m.auth_setPassword_subtitle() : m.auth_resetPassword_subtitle()}
				</p>
			</div>

			<form class="space-y-6" onsubmit={submit}>
				{#if submitError}
					<Alert.Root variant="destructive">
						<CircleAlert class="h-4 w-4" />
						<Alert.Description>{submitError}</Alert.Description>
					</Alert.Root>
				{/if}

				<div class="grid gap-2">
					<Label for="newPassword">{m.auth_resetPassword_newPassword()}</Label>
					<Input
						id="newPassword"
						type="password"
						autocomplete="new-password"
						required
						bind:ref={newPasswordInput}
						oninput={() => delete fieldErrors.newPassword}
						bind:value={newPassword}
						class={cn(fieldShakes.class('newPassword'))}
						aria-invalid={!!fieldErrors.newPassword}
						aria-describedby={fieldErrors.newPassword
							? 'newPassword-requirements newPassword-error'
							: 'newPassword-requirements'}
					/>
					<PasswordRequirements id="newPassword-requirements" password={newPassword} />
					<FieldError id="newPassword-error" message={fieldErrors.newPassword} />
				</div>

				<div class="grid gap-2">
					<Label for="confirmPassword">{m.auth_resetPassword_confirmPassword()}</Label>
					<Input
						id="confirmPassword"
						type="password"
						autocomplete="new-password"
						required
						bind:value={confirmPassword}
						class={cn(fieldShakes.class('confirmPassword'))}
						aria-invalid={!!fieldErrors.confirmPassword}
						aria-describedby={fieldErrors.confirmPassword ? 'confirmPassword-error' : undefined}
					/>
					<FieldError id="confirmPassword-error" message={fieldErrors.confirmPassword} />
				</div>

				<Button type="submit" class="w-full" disabled={isLoading || cooldown.active}>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else if isLoading}
						{invited ? m.auth_setPassword_submitting() : m.auth_resetPassword_submitting()}
					{:else}
						{invited ? m.auth_setPassword_submit() : m.auth_resetPassword_submit()}
					{/if}
				</Button>
			</form>
		</div>
	{:else}
		<div class="flex flex-col items-center gap-4 py-4">
			<IconCircle icon={Check} variant="success" />
			<div class="flex flex-col items-center gap-2 text-center">
				<h1 class="text-2xl font-bold tracking-tight">
					{invited ? m.auth_setPassword_successTitle() : m.auth_resetPassword_successTitle()}
				</h1>
				<p class="text-sm text-balance text-muted-foreground">
					{invited
						? m.auth_setPassword_successDescription()
						: m.auth_resetPassword_successDescription()}
				</p>
			</div>
			<Button href={resolve(routes.login)} class="min-h-11 w-full">
				{m.auth_resetPassword_signIn()}
			</Button>
		</div>
	{/if}
</AuthShell>
