<script lang="ts">
	import type { Snippet } from 'svelte';
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import {
		CircleAlert,
		Ban,
		Timer,
		TriangleAlert,
		Home,
		SearchX,
		WifiOff,
		type LucideIcon
	} from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		status: number;
		/** Replaces the default link to the dashboard. */
		action?: Snippet;
	}

	let { status, action }: Props = $props();

	function getErrorContent(status: number): {
		title: () => string;
		description: () => string;
		icon: LucideIcon;
		iconColor: string;
	} {
		switch (status) {
			case 429:
				return {
					title: m.error_429_title,
					description: m.error_429_description,
					icon: Timer,
					iconColor: 'text-warning'
				};
			case 404:
				return {
					title: m.error_404_title,
					description: m.error_404_description,
					icon: SearchX,
					iconColor: 'text-muted-foreground'
				};
			case 403:
				return {
					title: m.error_403_title,
					description: m.error_403_description,
					icon: Ban,
					iconColor: 'text-destructive'
				};
			case 500:
				return {
					title: m.error_500_title,
					description: m.error_500_description,
					icon: TriangleAlert,
					iconColor: 'text-destructive'
				};
			case 503:
				return {
					title: m.error_503_title,
					description: m.error_503_description,
					icon: WifiOff,
					iconColor: 'text-warning'
				};
			default:
				return {
					title: m.error_default_title,
					description: m.error_default_description,
					icon: CircleAlert,
					iconColor: 'text-warning'
				};
		}
	}

	let content = $derived(getErrorContent(status));
	let Icon = $derived(content.icon);
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: content.title() })}</title>
</svelte:head>

<Card.Root class="mx-auto w-full max-w-md text-center">
	<Card.Header class="[@media(max-height:40rem)]:py-3">
		<div
			class="mx-auto mb-4 flex h-24 w-24 items-center justify-center rounded-full bg-muted/50 p-4 [@media(max-height:40rem)]:hidden"
		>
			<Icon class="h-12 w-12 {content.iconColor}" aria-hidden="true" />
		</div>
		<p class="text-4xl leading-none font-extrabold tracking-tight">{status}</p>
		<h1 class="mt-2 text-xl font-semibold">{content.title()}</h1>
	</Card.Header>
	<Card.Content>
		<p class="text-sm text-balance text-muted-foreground">{content.description()}</p>
	</Card.Content>
	<Card.Footer class="flex justify-center">
		{#if action}
			{@render action()}
		{:else}
			<Button
				href={resolve(
					page.params.tenantId && page.data.destinations?.[0]?.isSingleWorkspace
						? `${routes.dashboard}?account`
						: routes.dashboard
				)}
				class="min-h-11 w-full sm:w-auto"
			>
				<Home aria-hidden="true" />
				{m.error_goHome()}
			</Button>
		{/if}
	</Card.Footer>
</Card.Root>
