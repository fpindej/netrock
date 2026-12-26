<script lang="ts">
	import { browserClient, getErrorMessage, getErrorCode } from '#lib/api';
	import { refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { onMount } from 'svelte';
	import * as m from '#lib/paraglide/messages';
	import { Button } from '#lib/components/ui/button';
	import { AuthShell } from '#lib/components/auth';
	import { IconCircle } from '#lib/components/common';
	import { Check, CircleAlert, LoaderCircle } from '@lucide/svelte';

	let { data } = $props();

	let status = $state<'verifying' | 'success' | 'error'>('verifying');
	let errorMessage = $state('');

	onMount(() => {
		if (data.token) {
			verify();
		} else {
			status = 'error';
			errorMessage = m.auth_verifyEmail_invalidLink();
		}
	});

	async function verify() {
		try {
			const { response, error: apiError } = await browserClient.POST('/api/auth/email/verify', {
				body: { token: data.token }
			});

			if (response.ok) {
				status = 'success';
				await refreshAll();
			} else {
				status = 'error';
				errorMessage = getErrorMessage(
					{ code: getErrorCode(apiError) },
					m.auth_verifyEmail_retry()
				);
			}
		} catch {
			status = 'error';
			errorMessage = m.auth_verifyEmail_retry();
		}
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_verifyEmail_title() })}</title>
	<meta name="description" content={m.meta_verifyEmail_description()} />
</svelte:head>

{#snippet nextStep()}
	<Button href={resolve(data.user ? routes.dashboard : routes.login)} class="min-h-11 w-full">
		{data.user ? m.auth_goHome() : m.auth_login_submit()}
	</Button>
{/snippet}

<AuthShell>
	<p class="sr-only" role="status">
		{status === 'verifying'
			? m.auth_verifyEmail_verifying()
			: status === 'success'
				? m.auth_verifyEmail_successDescription()
				: errorMessage}
	</p>
	<div>
		{#if status === 'verifying'}
			<div class="flex flex-col items-center gap-4 py-8">
				<LoaderCircle class="h-10 w-10 text-muted-foreground motion-safe:animate-spin" />
				<h1 class="text-center text-2xl font-bold">
					{m.auth_verifyEmail_verifying()}
				</h1>
			</div>
		{:else if status === 'success'}
			<div class="flex flex-col items-center gap-4 py-4">
				<IconCircle icon={Check} variant="success" />
				<div class="flex flex-col items-center gap-2 text-center">
					<h1 class="text-2xl font-bold">
						{m.auth_verifyEmail_successTitle()}
					</h1>
					<p class="text-sm text-balance text-muted-foreground">
						{m.auth_verifyEmail_successDescription()}
					</p>
				</div>
				{@render nextStep()}
			</div>
		{:else}
			<div class="flex flex-col items-center gap-4 py-4">
				<IconCircle icon={CircleAlert} variant="error" />
				<div class="flex flex-col items-center gap-2 text-center">
					<h1 class="text-2xl font-bold">
						{m.auth_verifyEmail_error()}
					</h1>
					<p class="text-sm text-balance text-muted-foreground">
						{errorMessage}
					</p>
				</div>
				{@render nextStep()}
			</div>
		{/if}
	</div>
</AuthShell>
