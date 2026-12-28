<script lang="ts">
	import { page } from '$app/state';
	import { useAssistant } from '#lib/components/assistant';
	import { workspaceLinks } from './workspace-nav';
	import * as Command from '#lib/components/ui/command';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { adminRoutes, getAdminSections, routes, type AdminGroup } from '#lib/config';
	import {
		shortcutsState,
		ShortcutAction,
		getShortcutSymbol
	} from '#lib/state/shortcuts.svelte.ts';
	import { toggleTheme } from '#lib/state/theme.svelte.ts';
	import { logout } from '#lib/auth';
	import * as m from '#lib/paraglide/messages';
	import { House, User, Settings, Sun, LogOut } from '@lucide/svelte';
	import { adminPageNav } from './admin-nav';
	import type { LucideIcon } from '@lucide/svelte';
	import type { User as UserType, WorkspaceAccess } from '#lib/types';

	interface Props {
		workspace?: WorkspaceAccess;
		workspaceLabel?: string;
		user: UserType | null | undefined;
	}

	let { user, workspace, workspaceLabel }: Props = $props();
	const assistant = useAssistant();
	let links = $derived(workspaceLinks(workspace, page.url, assistant, page.data.view));

	type CommandItem = {
		label: () => string;
		icon: LucideIcon;
		action: () => void;
		shortcut?: string;
	};

	type CommandSection = { group: AdminGroup; heading: () => string; items: CommandItem[] };

	function close() {
		shortcutsState.isCommandPaletteOpen = false;
	}

	const navItems: CommandItem[] = [
		{
			label: () => (links.length ? m.nav_accountOverview() : m.nav_dashboard()),
			icon: House,
			action: () => {
				close();
				goto(
					resolve(
						page.data.destinations?.[0]?.isSingleWorkspace
							? `${routes.dashboard}?account`
							: routes.dashboard
					)
				);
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

	const sectionHeadings: Record<AdminGroup, () => string> = {
		Accounts: m.commandPalette_admin,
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
			group: section.group,
			heading: sectionHeadings[section.group],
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

		{#if links.length}
			<Command.Group
				value="workspace"
				heading={workspaceLabel}
				class="[&_[data-slot=command-group-heading]]:wrap-anywhere"
			>
				{#each links as item (item.path)}
					<Command.Item
						aria-current={item.active ? 'page' : undefined}
						onSelect={() => {
							close();
							if (item.panel) assistant?.show();
							else goto(resolve(item.path));
						}}
					>
						<item.icon aria-hidden="true" />
						<span>{item.label()}</span>
					</Command.Item>
				{/each}
			</Command.Group>
		{/if}
		<Command.Group heading={links.length ? m.nav_account() : m.commandPalette_navigation()}>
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

		{#each adminSections as section (section.group)}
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
