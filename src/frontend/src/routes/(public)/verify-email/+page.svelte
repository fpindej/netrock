<script lang="ts">
	import { browserClient, getErrorMessage } from '#lib/api/index.ts';
	import { refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config/index.ts';
	import { onMount } from 'svelte';
	import * as m from '#lib/paraglide/messages.js';
	import { Button } from '#lib/components/ui/button/index.ts';
	import { AuthShell } from '#lib/components/auth/index.ts';
	import { IconCircle } from '#lib/components/common/index.ts';
	import { fly } from 'svelte/transition';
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
				errorMessage = getErrorMessage(apiError, m.auth_verifyEmail_error());
			}
		} catch {
			status = 'error';
			errorMessage = m.auth_verifyEmail_error();
		}
	}
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_verifyEmail_title() })}</title>
	<meta name="description" content={m.meta_verifyEmail_description()} />
</svelte:head>

<AuthShell>
	<div in:fly={{ y: 20, duration: 600, delay: 100 }}>
		{#if status === 'verifying'}
			<div class="flex flex-col items-center gap-4 py-8">
				<LoaderCircle class="h-10 w-10 animate-spin text-muted-foreground" />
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
				<div class="flex w-full flex-col gap-2">
					<a href={resolve(routes.dashboard)}>
						<Button class="w-full">{m.auth_verifyEmail_goToDashboard()}</Button>
					</a>
					<div class="text-center text-sm">
						<a
							href={resolve(routes.login)}
							class="inline-flex min-h-11 items-center font-medium text-primary hover:underline"
						>
							{m.auth_verifyEmail_goToLogin()}
						</a>
					</div>
				</div>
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
				<a
					href={resolve(routes.login)}
					class="inline-flex min-h-11 items-center text-sm font-medium text-primary hover:underline"
				>
					{m.common_backToLogin()}
				</a>
			</div>
		{/if}
	</div>
</AuthShell>
