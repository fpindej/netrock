<script lang="ts">
	import * as Command from '#lib/components/ui/command/index.ts';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes, getAdminSections, routes } from '#lib/config/index.ts';
	import {
		shortcutsState,
		ShortcutAction,
		getShortcutSymbol
	} from '#lib/state/shortcuts.svelte.ts';
	import { toggleTheme } from '#lib/state/theme.svelte.ts';
	import { logout } from '#lib/auth/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import { LayoutDashboard, User, Settings, Sun, LogOut } from '@lucide/svelte';
	import { adminPageNav } from './admin-nav';
	import type { LucideIcon } from '@lucide/svelte';
	import type { RoleScope, User as UserType } from '#lib/types/index.ts';

	interface Props {
		user: UserType | null | undefined;
	}

	let { user }: Props = $props();

	type CommandItem = {
		label: () => string;
		icon: LucideIcon;
		action: () => void;
		shortcut?: string;
	};

	type CommandSection = { scope: RoleScope; heading: () => string; items: CommandItem[] };

	function close() {
		shortcutsState.isCommandPaletteOpen = false;
	}

	const navItems: CommandItem[] = [
		{
			label: m.nav_dashboard,
			icon: LayoutDashboard,
			action: () => {
				close();
				goto(resolve(routes.dashboard));
			}
		},
		{
			label: m.profile_title,
			icon: User,
			action: () => {
				close();
				goto(resolve(routes.profile));
			}
		},
		{
			label: m.nav_settings,
			icon: Settings,
			action: () => {
				close();
				goto(resolve(routes.settings));
			},
			shortcut: getShortcutSymbol(ShortcutAction.Settings)
		}
	];

	const sectionHeadings: Record<RoleScope, () => string> = {
		Tenant: m.commandPalette_admin,
		Platform: m.commandPalette_platform
	};

	const actionItems: CommandItem[] = [
		{
			label: m.commandPalette_toggleTheme,
			icon: Sun,
			action: () => {
				toggleTheme();
				close();
			}
		},
		{
			label: m.nav_logout,
			icon: LogOut,
			action: () => {
				close();
				logout();
			},
			shortcut: getShortcutSymbol(ShortcutAction.Logout)
		}
	];

	let adminSections = $derived(
		getAdminSections(user).map((section): CommandSection => ({
			scope: section.scope,
			heading: sectionHeadings[section.scope],
			items: section.pages.map((key) => ({
				label: adminPageNav[key].label,
				icon: adminPageNav[key].icon,
				action: () => {
					close();
					goto(resolve(adminRoutes[key].path));
				}
			}))
		}))
	);
</script>

<Command.Dialog
	bind:open={shortcutsState.isCommandPaletteOpen}
	title={m.shortcuts_commandPalette()}
	description={m.commandPalette_placeholder()}
>
	<Command.Input placeholder={m.commandPalette_placeholder()} />
	<!-- From sm up the list grows to fit every group when the viewport has room, so no group starts hidden below the cut -->
	<Command.List class="sm:max-h-[min(34rem,calc(100dvh-11rem))]">
		<Command.Empty>{m.commandPalette_noResults()}</Command.Empty>

		<Command.Group heading={m.commandPalette_navigation()}>
			{#each navItems as item (item.label())}
				<Command.Item onSelect={item.action}>
					<item.icon />
					<span>{item.label()}</span>
					{#if item.shortcut}
						<Command.Shortcut>{item.shortcut}</Command.Shortcut>
					{/if}
				</Command.Item>
			{/each}
		</Command.Group>

		{#each adminSections as section (section.scope)}
			<Command.Group heading={section.heading()}>
				{#each section.items as item (item.label())}
					<Command.Item onSelect={item.action}>
						<item.icon />
						<span>{item.label()}</span>
					</Command.Item>
				{/each}
			</Command.Group>
		{/each}

		<Command.Separator />

		<Command.Group heading={m.commandPalette_actions()}>
			{#each actionItems as item (item.label())}
				<Command.Item onSelect={item.action}>
					<item.icon />
					<span>{item.label()}</span>
					{#if item.shortcut}
						<Command.Shortcut>{item.shortcut}</Command.Shortcut>
					{/if}
				</Command.Item>
			{/each}
		</Command.Group>
	</Command.List>
</Command.Dialog>
