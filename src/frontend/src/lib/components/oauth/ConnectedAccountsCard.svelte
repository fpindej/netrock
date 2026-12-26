<script lang="ts">
	import { onMount, tick } from 'svelte';
	import type { components } from '#lib/api/v1';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Badge } from '#lib/components/ui/badge';
	import { browserClient } from '#lib/api';
	import * as m from '#lib/paraglide/messages';
	import { startOAuthLink } from '#lib/utils/oauth.ts';
	import { Loader2 } from '@lucide/svelte';
	import ProviderIcon from './ProviderIcon.svelte';
	import DisconnectDialog from './DisconnectDialog.svelte';

	type Provider = components['schemas']['ExternalProviderResponse'];

	interface Props {
		linkedProviders: string[];
		hasPassword: boolean;
	}

	let { linkedProviders = $bindable(), hasPassword }: Props = $props();

	let availableProviders = $state<Provider[]>([]);
	let loadFailed = $state(false);
	let heading = $state<HTMLHeadingElement | null>(null);
	let pending = $state(false);
	let loadingProvider = $state<string | null>(null);
	let disconnectProvider = $state<Provider | null>(null);
	let disconnectDialogOpen = $state(false);

	let canDisconnect = $derived(linkedProviders.length > 1 || hasPassword);

	onMount(loadProviders);

	async function loadProviders() {
		if (pending) return;
		const retry = loadFailed;
		pending = true;
		try {
			const { response, data } = await browserClient.GET('/api/auth/external/providers');
			if (response.ok && data) {
				availableProviders = data;
				loadFailed = false;
			} else {
				loadFailed = true;
			}
		} catch {
			loadFailed = true;
		} finally {
			pending = false;
			if (retry && !loadFailed) {
				await tick();
				heading?.focus();
			}
		}
	}

	function isLinked(providerName: string): boolean {
		return linkedProviders.includes(providerName);
	}

	async function handleConnect(provider: string) {
		if (loadingProvider) return;
		loadingProvider = provider;

		const navigating = await startOAuthLink(provider);
		if (!navigating) {
			loadingProvider = null;
		}
	}

	function openDisconnectDialog(provider: Provider) {
		disconnectProvider = provider;
		disconnectDialogOpen = true;
	}

	function handleDisconnected() {
		const provider = disconnectProvider;
		if (provider) {
			linkedProviders = linkedProviders.filter((p) => p !== provider.name);
		}
	}
</script>

{#if loadFailed || availableProviders.length > 0}
	<Card.Root class="card-hover">
		<Card.Header>
			<Card.Title bind:ref={heading} tabindex={-1}>{m.settings_oauth_title()}</Card.Title>
			<Card.Description>{m.settings_oauth_description()}</Card.Description>
		</Card.Header>
		<Card.Content>
			{#if loadFailed}
				<p role="alert" class="mb-3 text-sm">
					{pending ? m.nav_loadingPage() : m.settings_oauth_loadError()}
				</p>
				<Button variant="outline" class="min-h-11" aria-disabled={pending} onclick={loadProviders}>
					{#if pending}<Loader2 class="animate-spin" />{/if}
					{m.error_tryAgain()}
				</Button>
			{:else}
				<div class="space-y-3">
					{#each availableProviders as provider (provider.name)}
						<div class="flex flex-wrap items-center justify-between gap-3 rounded-lg border p-3">
							<div class="flex min-w-0 items-center gap-3 wrap-anywhere">
								<ProviderIcon provider={provider.name} class="h-5 w-5 shrink-0" />
								<div>
									<p class="text-sm font-medium">{provider.displayName}</p>
									{#if isLinked(provider.name)}
										<Badge variant="default" class="mt-1">
											{m.settings_oauth_connected()}
										</Badge>
									{/if}
								</div>
							</div>
							<div class="flex flex-col gap-2 sm:flex-row sm:justify-end">
								{#if isLinked(provider.name)}
									<Button
										variant="outline"
										class="min-h-11 w-full sm:w-auto"
										disabled={!canDisconnect || loadingProvider !== null}
										onclick={() => openDisconnectDialog(provider)}
									>
										{m.settings_oauth_disconnect()}
									</Button>
								{:else}
									<Button
										variant="outline"
										class="min-h-11 w-full sm:w-auto"
										disabled={loadingProvider !== null}
										onclick={() => handleConnect(provider.name)}
									>
										{#if loadingProvider === provider.name}
											<Loader2 class="me-2 h-4 w-4 animate-spin" />
										{/if}
										{m.settings_oauth_connect()}
									</Button>
								{/if}
							</div>
						</div>
					{/each}
					{#if !canDisconnect && linkedProviders.length}
						<p class="text-xs text-muted-foreground">
							{m.settings_oauth_setPasswordHint()}
						</p>
					{/if}
				</div>
			{/if}
		</Card.Content>
	</Card.Root>
{/if}

{#if disconnectProvider}
	<DisconnectDialog
		bind:open={disconnectDialogOpen}
		provider={disconnectProvider.name}
		displayName={disconnectProvider.displayName}
		onDisconnected={handleDisconnected}
	/>
{/if}
