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
	import { getShortcutSymbol, ShortcutAction } from '#lib/state/shortcuts.svelte.ts';
	import { logout } from '#lib/auth';

	interface Props {
		user: User | null | undefined;
		/**
		 * `icon`: a round avatar button (mobile top bar). `row`: avatar and name across the sidebar
		 * footer, shrinking to the avatar in the collapsed rail; the menu opens upward.
		 */
		variant?: 'icon' | 'row';
	}

	let { user, variant = 'icon' }: Props = $props();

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

{#snippet avatar()}
	<Avatar.Root class="size-7 shrink-0">
		{#if avatarUrl}
			<Avatar.Image src={avatarUrl} alt={user?.username || m.common_user()} />
		{/if}
		<Avatar.Fallback class="text-xs">
			{getInitials(user?.username || m.common_user())}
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
					{@render avatar()}
					<!-- The visible name starts the accessible name, so voice control matches it. -->
					<span
						class="min-w-0 flex-1 truncate text-start text-sm font-medium group-data-[collapsible=icon]:sr-only"
					>
						{user?.username}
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
					{@render avatar()}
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
			<div class="flex flex-col space-y-1">
				<p class="truncate text-sm leading-none font-medium">{user?.username}</p>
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
		</DropdownMenu.Group>
		<DropdownMenu.Separator />
		<DropdownMenu.Item onclick={logout}>
			{m.nav_logout()}
			<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Logout)}</DropdownMenu.Shortcut>
		</DropdownMenu.Item>
	</DropdownMenu.Content>
</DropdownMenu.Root>
