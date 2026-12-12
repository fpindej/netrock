<script lang="ts">
	import * as Sidebar from '$lib/components/ui/sidebar';
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { adminRoutes, getAdminSections, routes, type AdminScope } from '$lib/config';
	import { LayoutDashboard, Package2, CircleHelp, Search, type IconProps } from '@lucide/svelte';
	import * as m from '$lib/paraglide/messages';
	import { ThemeToggle, LanguageSelector, UserNav } from '$lib/components/layout';
	import { adminPageNav } from './admin-nav';
	import { shortcutsState, ShortcutAction, getShortcutSymbol } from '$lib/state/shortcuts.svelte';
	import type { Component } from 'svelte';
	import type { User } from '$lib/types';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();

	const sidebar = Sidebar.useSidebar();
	let collapsed = $derived(sidebar.state === 'collapsed');

	type NavItem = { title: () => string; href: string; icon: Component<IconProps> };
	type NavSection = { scope: AdminScope; label: () => string; items: NavItem[] };

	const items: NavItem[] = [
		{
			title: m.nav_dashboard,
			href: resolve(routes.dashboard),
			icon: LayoutDashboard
		}
	];

	const sectionLabels: Record<AdminScope, () => string> = {
		tenant: m.nav_admin,
		platform: m.nav_platform
	};

	let adminSections = $derived(
		getAdminSections(user).map((section): NavSection => ({
			scope: section.scope,
			label: sectionLabels[section.scope],
			items: section.pages.map((key) => ({
				title: adminPageNav[key].label,
				href: resolve(adminRoutes[key].path),
				icon: adminPageNav[key].icon
			}))
		}))
	);

	function isActive(href: string): boolean {
		const pathname = page.url.pathname;
		if (href === resolve(routes.dashboard)) {
			return pathname === href;
		}
		return pathname.startsWith(href);
	}

	function handleNavigate() {
		if (sidebar.isMobile) {
			sidebar.setOpenMobile(false);
		}
	}
</script>

<!-- eslint-disable svelte/no-navigation-without-resolve -- hrefs are pre-resolved using resolve() in items and adminSections -->
<Sidebar.Root collapsible="icon" class="ps-[env(safe-area-inset-left,0px)]">
	<Sidebar.Header>
		<Sidebar.Menu>
			<Sidebar.MenuItem>
				<Sidebar.MenuButton size="lg">
					{#snippet child({ props })}
						<a href={resolve(routes.dashboard)} onclick={handleNavigate} {...props}>
							<div
								class="flex aspect-square size-8 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground"
							>
								<Package2 class="size-4" />
							</div>
							<span class="truncate font-semibold">{m.app_name()}</span>
						</a>
					{/snippet}
				</Sidebar.MenuButton>
			</Sidebar.MenuItem>
		</Sidebar.Menu>
	</Sidebar.Header>
	<Sidebar.Content>
		<Sidebar.Group class="py-0">
			<Sidebar.GroupContent>
				<Sidebar.Menu>
					<Sidebar.MenuItem>
						<Sidebar.MenuButton
							tooltipContent={m.shortcuts_commandPalette()}
							onclick={() => {
								shortcutsState.isCommandPaletteOpen = true;
								if (sidebar.isMobile) sidebar.setOpenMobile(false);
							}}
						>
							<Search />
							<span class="flex-1 truncate text-muted-foreground">{m.commandPalette_search()}</span>
							<kbd
								class="pointer-events-none ms-auto inline-flex h-5 shrink-0 items-center rounded border bg-muted px-1 font-mono text-[10px] font-medium text-muted-foreground select-none group-data-[collapsible=icon]:hidden"
							>
								{getShortcutSymbol(ShortcutAction.CommandPalette)}
							</kbd>
						</Sidebar.MenuButton>
					</Sidebar.MenuItem>
				</Sidebar.Menu>
			</Sidebar.GroupContent>
		</Sidebar.Group>
		<Sidebar.Separator />
		<Sidebar.Group>
			<Sidebar.GroupContent>
				<Sidebar.Menu>
					{#each items as item (item.href)}
						<Sidebar.MenuItem>
							<Sidebar.MenuButton tooltipContent={item.title()} isActive={isActive(item.href)}>
								{#snippet child({ props })}
									<a
										href={item.href}
										onclick={handleNavigate}
										aria-current={isActive(item.href) ? 'page' : undefined}
										{...props}
									>
										<item.icon />
										<span>{item.title()}</span>
									</a>
								{/snippet}
							</Sidebar.MenuButton>
						</Sidebar.MenuItem>
					{/each}
				</Sidebar.Menu>
			</Sidebar.GroupContent>
		</Sidebar.Group>
		{#each adminSections as section (section.scope)}
			<Sidebar.Group>
				<Sidebar.GroupLabel>{section.label()}</Sidebar.GroupLabel>
				<Sidebar.GroupContent>
					<Sidebar.Menu>
						{#each section.items as item (item.href)}
							<Sidebar.MenuItem>
								<Sidebar.MenuButton tooltipContent={item.title()} isActive={isActive(item.href)}>
									{#snippet child({ props })}
										<a
											href={item.href}
											onclick={handleNavigate}
											aria-current={isActive(item.href) ? 'page' : undefined}
											{...props}
										>
											<item.icon />
											<span>{item.title()}</span>
										</a>
									{/snippet}
								</Sidebar.MenuButton>
							</Sidebar.MenuItem>
						{/each}
					</Sidebar.Menu>
				</Sidebar.GroupContent>
			</Sidebar.Group>
		{/each}
	</Sidebar.Content>
	<Sidebar.Footer class="pb-[max(0.5rem,env(safe-area-inset-bottom,0px))]">
		{#if !sidebar.isMobile}
			<div class="flex items-center gap-1 group-data-[collapsible=icon]:flex-col">
				<LanguageSelector />
				<ThemeToggle {collapsed} />
				<div class="flex-1 group-data-[collapsible=icon]:hidden"></div>
				{#if user}
					<UserNav {user} />
				{/if}
			</div>
			<Sidebar.Separator />
			<Sidebar.Menu>
				<Sidebar.MenuItem>
					<Sidebar.MenuButton
						tooltipContent={m.shortcuts_help()}
						onclick={() => (shortcutsState.isHelpOpen = true)}
					>
						<CircleHelp />
						<span class="flex-1">{m.shortcuts_help()}</span>
						<kbd
							class="pointer-events-none ms-auto inline-flex h-5 shrink-0 items-center rounded border bg-muted px-1 font-mono text-[10px] font-medium text-muted-foreground select-none group-data-[collapsible=icon]:hidden"
						>
							{getShortcutSymbol(ShortcutAction.Help)}
						</kbd>
					</Sidebar.MenuButton>
				</Sidebar.MenuItem>
			</Sidebar.Menu>
		{/if}
	</Sidebar.Footer>
</Sidebar.Root>
