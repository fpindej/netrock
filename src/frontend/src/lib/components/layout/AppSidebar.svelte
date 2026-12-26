<script lang="ts">
	import * as Sidebar from '#lib/components/ui/sidebar';
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { adminRoutes, getAdminSections, routes } from '#lib/config';
	import {
		LayoutDashboard,
		Package2,
		CircleHelp,
		Search,
		Settings,
		type LucideIcon
	} from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { ThemeToggle, LanguageSelector, UserNav } from '#lib/components/layout';
	import { adminPageNav } from './admin-nav';
	import { isNavPathActive } from './nav-active';
	import {
		shortcutsState,
		ShortcutAction,
		type ShortcutActionType,
		getShortcutSymbol
	} from '#lib/state/shortcuts.svelte.ts';
	import type { RoleScope, User } from '#lib/types';
	import type { Path } from '$app/types';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();

	const sidebar = Sidebar.useSidebar();
	let collapsed = $derived(sidebar.state === 'collapsed');

	/** `exact` entries are active only on their own path, others also on the pages below it. */
	type NavItem = {
		title: () => string;
		path: Path;
		icon: LucideIcon;
		exact?: boolean;
		shortcut?: ShortcutActionType;
	};
	type NavSection = { scope: RoleScope; label: () => string; items: NavItem[] };

	const items: NavItem[] = [
		{
			title: m.nav_dashboard,
			path: routes.dashboard,
			icon: LayoutDashboard,
			exact: true
		}
	];

	const settingsItem: NavItem = {
		title: m.nav_settings,
		path: routes.settings,
		icon: Settings,
		shortcut: ShortcutAction.Settings
	};

	const sectionLabels: Record<RoleScope, () => string> = {
		Tenant: m.nav_admin,
		Platform: m.nav_platform
	};

	let adminSections = $derived(
		getAdminSections(user).map((section): NavSection => ({
			scope: section.scope,
			label: sectionLabels[section.scope],
			items: section.pages.map((key) => ({
				title: adminPageNav[key].label,
				path: adminRoutes[key].path,
				icon: adminPageNav[key].icon
			}))
		}))
	);

	function isActive(item: NavItem): boolean {
		return isNavPathActive(page.url.pathname, item.path, item.exact);
	}

	function handleNavigate() {
		if (sidebar.isMobile) {
			sidebar.setOpenMobile(false);
		}
	}

	/** The current page keeps the accent on its icon only; the row itself stays a quiet tint. */
	const itemClass = 'data-[active=true]:[&>svg]:text-primary';
	const kbdClass =
		'pointer-events-none ms-auto inline-flex h-5 shrink-0 items-center rounded border bg-background px-1 font-mono text-xs text-muted-foreground select-none group-data-[collapsible=icon]:hidden';
</script>

{#snippet navLink(item: NavItem)}
	<Sidebar.MenuItem>
		<Sidebar.MenuButton
			tooltipContent={item.title()}
			isActive={isActive(item)}
			class={itemClass}
			onclick={handleNavigate}
		>
			{#snippet child({ props })}
				<a href={resolve(item.path)} aria-current={isActive(item) ? 'page' : undefined} {...props}>
					<item.icon />
					<span class="min-w-0 flex-1 truncate">{item.title()}</span>
					{#if item.shortcut}
						<kbd class={kbdClass}>{getShortcutSymbol(item.shortcut)}</kbd>
					{/if}
				</a>
			{/snippet}
		</Sidebar.MenuButton>
	</Sidebar.MenuItem>
{/snippet}

<Sidebar.Root collapsible="icon">
	<!-- Brand and the collapse control share one row; in the collapsed rail they stack, so the
	     control to expand again stays in reach of the pointer as well as the shortcut. -->
	<Sidebar.Header
		class="flex-row items-center gap-1 pt-[max(0.5rem,env(safe-area-inset-top,0px))] group-data-[collapsible=icon]:flex-col"
	>
		<Sidebar.Menu class="min-w-0 flex-1">
			<Sidebar.MenuItem>
				<Sidebar.MenuButton size="lg" class="hover:bg-transparent" onclick={handleNavigate}>
					{#snippet child({ props })}
						<a href={resolve(routes.dashboard)} {...props}>
							<span
								class="flex aspect-square size-8 shrink-0 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground"
							>
								<Package2 class="size-4" aria-hidden="true" />
							</span>
							<span class="truncate font-semibold tracking-tight">{m.app_name()}</span>
						</a>
					{/snippet}
				</Sidebar.MenuButton>
			</Sidebar.MenuItem>
		</Sidebar.Menu>
		<Sidebar.Trigger
			class="size-11 shrink-0 text-muted-foreground group-data-[collapsible=icon]:size-8 group-data-[collapsible=icon]:pointer-coarse:size-11"
		/>
	</Sidebar.Header>
	<Sidebar.Content>
		<Sidebar.Group class="py-0">
			<Sidebar.GroupContent>
				<Sidebar.Menu>
					<Sidebar.MenuItem>
						<Sidebar.MenuButton
							tooltipContent={m.shortcuts_commandPalette()}
							class="border bg-background shadow-xs group-data-[collapsible=icon]:border-transparent group-data-[collapsible=icon]:bg-transparent group-data-[collapsible=icon]:shadow-none hover:bg-background"
							onclick={() => {
								shortcutsState.isCommandPaletteOpen = true;
								if (sidebar.isMobile) sidebar.setOpenMobile(false);
							}}
						>
							<Search />
							<span class="flex-1 truncate text-muted-foreground">{m.commandPalette_search()}</span>
							<kbd class={kbdClass}>{getShortcutSymbol(ShortcutAction.CommandPalette)}</kbd>
						</Sidebar.MenuButton>
					</Sidebar.MenuItem>
				</Sidebar.Menu>
			</Sidebar.GroupContent>
		</Sidebar.Group>
		<Sidebar.Group>
			<Sidebar.GroupContent>
				<Sidebar.Menu>
					{#each items as item (item.path)}
						{@render navLink(item)}
					{/each}
				</Sidebar.Menu>
			</Sidebar.GroupContent>
		</Sidebar.Group>
		{#each adminSections as section (section.scope)}
			<Sidebar.Group>
				<Sidebar.GroupLabel>{section.label()}</Sidebar.GroupLabel>
				<Sidebar.GroupContent>
					<Sidebar.Menu>
						{#each section.items as item (item.path)}
							{@render navLink(item)}
						{/each}
					</Sidebar.Menu>
				</Sidebar.GroupContent>
			</Sidebar.Group>
		{/each}
	</Sidebar.Content>
	<Sidebar.Footer class="pb-[max(0.5rem,env(safe-area-inset-bottom,0px))]">
		<Sidebar.Menu>
			{@render navLink(settingsItem)}
			<Sidebar.MenuItem>
				<Sidebar.MenuButton
					tooltipContent={m.shortcuts_help()}
					onclick={() => {
						shortcutsState.isHelpOpen = true;
						if (sidebar.isMobile) sidebar.setOpenMobile(false);
					}}
				>
					<CircleHelp />
					<span class="min-w-0 flex-1 truncate">{m.shortcuts_help()}</span>
					<kbd class={kbdClass}>{getShortcutSymbol(ShortcutAction.Help)}</kbd>
				</Sidebar.MenuButton>
			</Sidebar.MenuItem>
		</Sidebar.Menu>
		<Sidebar.Separator class="mx-0" />
		<div class="flex items-center gap-1 group-data-[collapsible=icon]:flex-col">
			{#if user}
				<div class="min-w-0 flex-1 group-data-[collapsible=icon]:flex-none">
					<UserNav {user} variant="row" />
				</div>
			{/if}
			<LanguageSelector />
			<ThemeToggle {collapsed} />
		</div>
	</Sidebar.Footer>
</Sidebar.Root>
