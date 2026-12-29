<script lang="ts">
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { cn } from '#lib/utils';
	import { createShake, createCooldown, healthState } from '#lib/state';
	import { refreshAll } from '$app/navigation';
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Checkbox } from '#lib/components/ui/checkbox';
	import { Label } from '#lib/components/ui/label';
	import * as Form from '#lib/components/ui/form';
	import * as m from '#lib/paraglide/messages';
	import { Loader2 } from '@lucide/svelte';
	import { AuthShell, TwoFactorStep } from '#lib/components/auth';
	import { OAuthProviderButtons } from '#lib/components/oauth';
	import { toast } from '#lib/components/ui/sonner';
	import { loginSchema } from '#lib/schemas/auth.ts';
	import { superForm, defaults } from 'sveltekit-superforms';
	import { zod } from 'sveltekit-superforms/adapters/zod4';

	interface Props {
		apiUrl?: string;
		prefillEmail?: string;
	}

	let { apiUrl, prefillEmail }: Props = $props();

	const shake = createShake();
	const cooldown = createCooldown();

	let challengeToken = $state('');
	let requiresTwoFactor = $state(false);
	let sessionError = $state('');

	let isApiOnline = $derived(!healthState.checked || healthState.online);

	const superform = superForm(defaults(zod(loginSchema)), {
		SPA: true,
		validators: zod(loginSchema),
		async onUpdate({ form, cancel }) {
			if (!form.valid) return;
			// The API owns this submission. Avoid a second form reset and page refresh.
			cancel();
			if (!isApiOnline || cooldown.active) return;
			sessionError = '';

			try {
				const {
					response,
					data,
					error: apiError
				} = await browserClient.POST('/api/auth/login', {
					body: {
						username: form.data.email,
						password: form.data.password,
						rememberMe: form.data.rememberMe
					}
				});

				if (response.ok && data) {
					if (data.requiresTwoFactor && data.challengeToken) {
						challengeToken = data.challengeToken;
						$formData.password = '';
						requiresTwoFactor = true;
					} else {
						await completeLogin();
					}
				} else {
					handleMutationError(response, apiError, {
						cooldown,
						fallback: m.auth_login_error(),
						onRateLimited: () => shake.trigger(),
						onError() {
							const errorMessage = getErrorMessage(apiError, m.auth_login_error());
							toast.error(m.auth_login_failed(), { description: errorMessage });
							shake.trigger();
						}
					});
				}
			} catch {
				toast.error(m.auth_login_failed(), { description: m.auth_login_error() });
				shake.trigger();
			}
		}
	});

	const { form: formData, submitting, enhance } = superform;

	let prefillApplied = false;
	$effect(() => {
		if (!prefillApplied && prefillEmail) {
			$formData.email = prefillEmail;
			prefillApplied = true;
		}
	});

	async function completeLogin() {
		// The login page's server load redirects once the browser returns the session cookies.
		await refreshAll();
		if (page.data.user) {
			toast.success(m.auth_login_success());
			return;
		}

		handleTwoFactorBack();
		$formData.password = '';
		sessionError =
			page.url.protocol === 'http:' ? m.auth_login_sessionHttp() : m.auth_login_sessionMissing();
	}

	function handleTwoFactorBack() {
		requiresTwoFactor = false;
		challengeToken = '';
	}
</script>

<AuthShell cardClass={cn(shake.active && 'animate-shake border-destructive')}>
	{#snippet extras()}
		<div
			class="group mt-3 flex cursor-default items-center gap-2 self-start rounded-lg px-2 py-1.5 text-xs text-muted-foreground/60 transition-colors hover:bg-muted/50 hover:text-muted-foreground sm:absolute sm:start-[max(1rem,env(safe-area-inset-left,0px))] sm:bottom-[max(1rem,env(safe-area-inset-bottom,0px))] sm:mt-0"
			title={apiUrl}
		>
			<span
				aria-hidden="true"
				class={cn('size-1.5 rounded-full', isApiOnline ? 'bg-success' : 'bg-destructive')}
			></span>
			<span class="hidden group-hover:inline">{apiUrl ?? 'API'}</span>
		</div>
	{/snippet}

	{#if requiresTwoFactor}
		<TwoFactorStep {challengeToken} onSuccess={completeLogin} onBack={handleTwoFactorBack} />
	{:else}
		<div class="flex flex-col gap-4">
			<div class="flex flex-col items-center gap-2 text-center">
				<h1 class="text-2xl font-bold tracking-tight">
					{m.auth_login_title()}
				</h1>
				<p class="text-sm text-balance text-muted-foreground">
					{m.auth_login_subtitle()}
				</p>
			</div>

			<form method="POST" use:enhance class="space-y-4">
				<Form.Field form={superform} name="email">
					<Form.Control>
						{#snippet children({ props })}
							<Form.Label>{m.auth_login_email()}</Form.Label>
							<Input
								{...props}
								type="email"
								autocomplete="email"
								required
								bind:value={$formData.email}
								disabled={$submitting}
							/>
						{/snippet}
					</Form.Control>
					<Form.FieldErrors />
				</Form.Field>

				<div class="grid gap-0">
					<Form.Field form={superform} name="password">
						<Form.Control>
							{#snippet children({ props })}
								<div class="flex flex-wrap items-center justify-between gap-x-2">
									<Form.Label>{m.auth_login_password()}</Form.Label>
									<a
										href={resolve(routes.forgotPassword)}
										class="inline-flex min-h-11 items-center text-sm font-medium text-primary hover:underline"
									>
										{m.auth_login_forgotPassword()}
									</a>
								</div>
								<Input
									{...props}
									type="password"
									autocomplete="current-password"
									required
									bind:value={$formData.password}
									disabled={$submitting}
								/>
							{/snippet}
						</Form.Control>
						<Form.FieldErrors />
					</Form.Field>

					<div class="flex items-center gap-2">
						<Checkbox id="rememberMe" bind:checked={$formData.rememberMe} disabled={$submitting} />
						<Label
							for="rememberMe"
							class="flex min-h-11 cursor-pointer items-center text-sm font-normal"
						>
							{m.auth_login_rememberMe()}
						</Label>
					</div>
				</div>

				{#if sessionError}
					<p role="alert" class="text-sm text-destructive">{sessionError}</p>
				{/if}

				<Button
					type="submit"
					class="relative h-auto min-h-11 w-full px-10 whitespace-normal"
					aria-busy={$submitting}
					disabled={!isApiOnline || $submitting || cooldown.active}
				>
					{#if cooldown.active}
						{m.common_waitSeconds({ seconds: cooldown.remaining })}
					{:else}
						{#if $submitting}
							<span aria-hidden="true" class="pending-indicator absolute start-4">
								<Loader2 class="size-4 motion-safe:animate-spin" />
							</span>
						{/if}
						{isApiOnline ? m.auth_login_submit() : m.auth_login_apiOffline()}
					{/if}
				</Button>
			</form>

			<OAuthProviderButtons />

			<div class="text-center text-sm">
				<span class="text-muted-foreground">{m.auth_login_noAccount()}</span>
				<a
					href={resolve(routes.register)}
					class="ms-1 inline-flex min-h-11 items-center font-medium text-primary hover:underline"
				>
					{m.auth_login_signUp()}
				</a>
			</div>
		</div>
	{/if}
</AuthShell>
