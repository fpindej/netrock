<script lang="ts">
	import { Button } from '#lib/components/ui/button';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import * as m from '#lib/paraglide/messages';
	import { CircleAlert } from '@lucide/svelte';
	import { IconCircle } from '#lib/components/common';
	import { AuthShell } from '#lib/components/auth';
	import { getErrorMessage } from '#lib/api';

	let { data } = $props();

	const errorMessage = $derived(
		getErrorMessage({ code: data.error }, m.oauth_callback_errorDescription(), {
			provider_denied: m.oauth_callback_providerDenied,
			auth_login_account_locked: m.oauth_callback_accountLocked
		})
	);
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.oauth_callback_errorTitle() })}</title>
</svelte:head>

<AuthShell>
	<div class="flex flex-col items-center gap-4 py-4">
		<IconCircle icon={CircleAlert} variant="error" size="md" />
		<div class="flex flex-col items-center gap-2 text-center">
			<h1 class="text-xl font-bold">{m.oauth_callback_errorTitle()}</h1>
			<p class="text-sm text-balance text-muted-foreground">
				{errorMessage}
			</p>
		</div>
		<Button href={resolve(data.user ? routes.settings : routes.login)} class="min-h-11 w-full">
			{data.user ? m.nav_settings() : m.common_backToLogin()}
		</Button>
	</div>
</AuthShell>
