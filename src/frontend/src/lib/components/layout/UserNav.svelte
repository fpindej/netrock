<script lang="ts">
	import * as Avatar from '#lib/components/ui/avatar';
	import { Button } from '#lib/components/ui/button';
	import * as DropdownMenu from '#lib/components/ui/dropdown-menu';
	import { ChevronsUpDown, CircleHelp, Languages, LogOut, SunMoon } from '@lucide/svelte';
	import { LANGUAGE_METADATA } from '#lib/config';
	import { getLocale, locales, setLocale } from '#lib/paraglide/runtime';
	import { getTheme, setTheme } from '#lib/state/theme.svelte.ts';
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

	const themes = [
		{ value: 'light', label: m.theme_light },
		{ value: 'dark', label: m.theme_dark },
		{ value: 'system', label: m.theme_system }
	] as const;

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
	<Avatar.Root class="size-6 shrink-0" aria-hidden={decorative ? 'true' : undefined}>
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
					class="h-auto min-h-11 w-full min-w-0 justify-start gap-1 px-1 font-normal group-data-[collapsible=icon]:justify-center group-data-[collapsible=icon]:px-0 hover:bg-muted hover:text-foreground has-[>svg]:px-1 dark:hover:bg-muted"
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
	<!-- Everything about the person and their preferences: who is signed in, language, theme,
	     keyboard help and log out. Pages (Profile, Settings) live in the navigation. -->
	<DropdownMenu.Content
		class="w-60"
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
			<DropdownMenu.Sub>
				<DropdownMenu.SubTrigger>
					<Languages class="size-4 text-muted-foreground" aria-hidden="true" />
					{m.common_language()}
				</DropdownMenu.SubTrigger>
				<DropdownMenu.SubContent>
					<DropdownMenu.RadioGroup value={getLocale()}>
						{#each locales as code (code)}
							<DropdownMenu.RadioItem value={code} onclick={() => setLocale(code)}>
								<span class={`fi fi-${LANGUAGE_METADATA[code].flag} h-3 w-4 rounded-sm`}></span>
								{LANGUAGE_METADATA[code].label}
							</DropdownMenu.RadioItem>
						{/each}
					</DropdownMenu.RadioGroup>
				</DropdownMenu.SubContent>
			</DropdownMenu.Sub>
			<DropdownMenu.Sub>
				<DropdownMenu.SubTrigger>
					<SunMoon class="size-4 text-muted-foreground" aria-hidden="true" />
					{m.common_theme()}
				</DropdownMenu.SubTrigger>
				<DropdownMenu.SubContent>
					<DropdownMenu.RadioGroup value={getTheme()}>
						{#each themes as theme (theme.value)}
							<DropdownMenu.RadioItem value={theme.value} onclick={() => setTheme(theme.value)}>
								{theme.label()}
							</DropdownMenu.RadioItem>
						{/each}
					</DropdownMenu.RadioGroup>
				</DropdownMenu.SubContent>
			</DropdownMenu.Sub>
			<DropdownMenu.Item onclick={onOpenHelp}>
				<CircleHelp class="size-4 text-muted-foreground" aria-hidden="true" />
				{m.shortcuts_help()}
				<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Help)}</DropdownMenu.Shortcut>
			</DropdownMenu.Item>
		</DropdownMenu.Group>
		<DropdownMenu.Separator />
		<DropdownMenu.Item onclick={logout}>
			<LogOut class="size-4 text-muted-foreground" aria-hidden="true" />
			{m.nav_logout()}
			<DropdownMenu.Shortcut>{getShortcutSymbol(ShortcutAction.Logout)}</DropdownMenu.Shortcut>
		</DropdownMenu.Item>
	</DropdownMenu.Content>
</DropdownMenu.Root>
