<script lang="ts">
	import { SidebarTrigger } from '#lib/components/ui/sidebar';
	import { Button } from '#lib/components/ui/button';
	import { UserNav } from '#lib/components/layout';
	import { shortcutsState } from '#lib/state/shortcuts.svelte.ts';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { Search } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { User } from '#lib/types';

	interface Props {
		workspaceLabel?: string;
		tenantId?: string;
		user: User | null | undefined;
	}

	let { user, workspaceLabel, tenantId }: Props = $props();
</script>

<!-- Mobile only: the desktop shell has no top bar. Language, theme and help live in the drawer
     footer, so the bar keeps to navigation, search and the account at 320px. -->
<header
	class="flex shrink-0 items-center gap-1 border-b bg-background px-2 pt-[env(safe-area-inset-top,0px)] md:hidden"
>
	<SidebarTrigger class="size-11" />
	<a
		href={tenantId ? resolve(`t/${tenantId}`) : resolve(routes.dashboard)}
		data-sveltekit-preload-data="false"
		class="flex min-h-11 min-w-0 items-center gap-2 rounded-md px-1 font-semibold"
	>
		<span
			class="flex size-7 shrink-0 items-center justify-center rounded-md bg-primary text-primary-foreground"
		>
			<span aria-hidden="true">{m.app_name().charAt(0)}</span>
		</span>
		<span class="truncate">{workspaceLabel ?? m.app_name()}</span>
	</a>
	<div class="flex-1"></div>
	<Button
		variant="ghost"
		size="icon"
		class="min-h-11 min-w-11"
		onclick={() => (shortcutsState.isCommandPaletteOpen = true)}
		aria-label={m.shortcuts_commandPalette()}
	>
		<Search class="size-4" />
	</Button>
	{#if user}
		<UserNav {user} />
	{/if}
</header>
