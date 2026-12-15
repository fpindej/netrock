<script lang="ts">
	import { onMount } from 'svelte';
	import { browserClient } from '#lib/api/index.ts';
	import type { components } from '#lib/api/v1.js';
	import { Separator } from '#lib/components/ui/separator/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import { startOAuthChallenge } from '#lib/utils/oauth.ts';
	import OAuthProviderButton from './OAuthProviderButton.svelte';

	type Provider = components['schemas']['ExternalProviderResponse'];

	let providers = $state<Provider[]>([]);
	let loadingProvider = $state<string | null>(null);

	onMount(async () => {
		try {
			const { response, data } = await browserClient.GET('/api/auth/external/providers');
			if (response.ok && data) {
				providers = data;
			}
		} catch {
			// Silently fail - no OAuth buttons shown
		}
	});

	async function handleChallenge(provider: string) {
		if (loadingProvider) return;
		loadingProvider = provider;

		const navigating = await startOAuthChallenge(provider);
		if (!navigating) {
			loadingProvider = null;
		}
	}
</script>

{#if providers.length > 0}
	<div class="mt-6 space-y-4">
		<div class="relative flex items-center">
			<Separator class="flex-1" />
			<span class="mx-4 shrink-0 text-xs text-muted-foreground">
				{m.oauth_orContinueWith()}
			</span>
			<Separator class="flex-1" />
		</div>
		<div class="grid gap-2">
			{#each providers as provider (provider.name)}
				{@const name = provider.name}
				<OAuthProviderButton
					provider={name}
					displayName={provider.displayName}
					loading={loadingProvider === name}
					disabled={loadingProvider !== null}
					onclick={() => handleChallenge(name)}
				/>
			{/each}
		</div>
	</div>
{/if}
