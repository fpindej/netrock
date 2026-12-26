<script lang="ts">
	import * as Avatar from '#lib/components/ui/avatar';
	import { Button } from '#lib/components/ui/button';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu';
	import { ChevronsUpDown } from '@lucide/svelte';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import * as m from '#lib/paraglide/messages';
	import type { User } from '#lib/types';
	import {
		getShortcutSymbol,
		ShortcutAction,
		shortcutsState
	} from '#lib/state/shortcuts.svelte.ts';
	import { getUserDisplayName } from '#lib/utils';
	import { logout } from '#lib/auth';

	interface Props {
		user: User | null | undefined;
		/**
		 * `icon`: a round avatar button (mobile top bar). `row`: avatar and name across the sidebar
		 * footer, shrinking to the avatar in the collapsed rail; the menu opens upward.
		 */
		variant?: 'icon' | 'row';
		/** Opens the keyboard shortcuts help; the sidebar passes one that closes the mobile drawer first. */
		onOpenHelp?: () => void;
	}

	let {
		user,
		variant = 'icon',
		onOpenHelp = () => (shortcutsState.isHelpOpen = true)
	}: Props = $props();

	const displayName = $derived(user ? getUserDisplayName(user) : m.common_user());

	// Avatar URL - stable until user object changes via refreshAll
	const avatarUrl = $derived(user?.hasAvatar ? `/api/users/${user.id}/avatar` : null);

	function getInitials(name: string) {
		return name
			.split(' ')
			.map((n) => n[0])
			.join('')
			.toUpperCase()
			.slice(0, 2);
	}
</script>

<!-- Decorative beside a visible name (row), the only content of the icon button otherwise. -->
{#snippet avatar(decorative: boolean)}
	<Avatar.Root class="size-7 shrink-0" aria-hidden={decorative ? 'true' : undefined}>
		{#if avatarUrl}
			<Avatar.Image src={avatarUrl} alt={decorative ? '' : displayName} />
		{/if}
		<Avatar.Fallback class="text-xs">
			{getInitials(displayName)}
		</Avatar.Fallback>
	</Avatar.Root>
{/snippet}

<DropdownMenu.Root>
	<DropdownMenu.Trigger>
		{#snippet child({ props })}
			{#if variant === 'row'}
				<Button
					variant="ghost"
					class="h-auto min-h-11 w-full min-w-11 justify-start gap-2 px-2 font-normal group-data-[collapsible=icon]:justify-center group-data-[collapsible=icon]:px-0"
					{...props}
				>
					{@render avatar(true)}
					<!-- The visible name starts the accessible name, so voice control matches it. -->
					<span
						class="min-w-0 flex-1 truncate text-start text-sm font-medium group-data-[collapsible=icon]:sr-only"
					>
						{displayName}
					</span>
					<span class="sr-only">{m.nav_accountMenu()}</span>
					<ChevronsUpDown
						class="size-4 shrink-0 text-muted-foreground group-data-[collapsible=icon]:hidden"
						aria-hidden="true"
					/>
				</Button>
			{:else}
				<Button
					variant="ghost"
					size="icon"
					class="min-h-11 min-w-11 rounded-full"
					aria-label={m.nav_accountMenu()}
					{...props}
				>
					{@render avatar(false)}
				</Button>
			{/if}
		{/snippet}
	</DropdownMenu.Trigger>
	<DropdownMenu.Content
		class="w-56"
		align={variant === 'row' ? 'start' : 'end'}
		side={variant === 'row' ? 'top' : 'bottom'}
	>
		<DropdownMenu.Label class="font-normal">
			<div class="flex min-w-0 flex-col gap-1">
				<p class="truncate text-sm leading-none font-medium">{displayName}</p>
				{#if user && user.email !== displayName}
					<p class="truncate text-xs leading-none text-muted-foreground">{user.email}</p>
				{/if}
			</div>
		</DropdownMenu.Label>
		<DropdownMenu.Separator />
		<DropdownMenu.Group>
			<DropdownMenu.Item onclick={() => goto(resolve(routes.profile))}>
				{m.nav_profile()}
			</DropdownMenu.Item>
			<DropdownMenu.Item onclick={() => goto(resolve(routes.settings))}>
				{m.nav_settings()}
				<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Settings)}</DropdownMenu.Shortcut>
			</DropdownMenu.Item>
			<DropdownMenu.Item onclick={onOpenHelp}>
				{m.shortcuts_help()}
				<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Help)}</DropdownMenu.Shortcut>
			</DropdownMenu.Item>
		</DropdownMenu.Group>
		<DropdownMenu.Separator />
		<DropdownMenu.Item onclick={logout}>
			{m.nav_logout()}
			<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Logout)}</DropdownMenu.Shortcut>
		</DropdownMenu.Item>
	</DropdownMenu.Content>
</DropdownMenu.Root>
