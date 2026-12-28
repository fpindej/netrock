<script lang="ts">
	import { workspaceLinks } from './workspace-nav';
	import { WorkspacePicker } from '#lib/components/workspaces';
	import { useAssistant } from '#lib/components/assistant';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import { Button } from '#lib/components/ui/button';
	import { page } from '$app/state';
	import { beforeNavigate } from '$app/navigation';
	import { focusPage } from '#lib/utils/navigation-focus.ts';
	import { resolve } from '$app/paths';
	import { adminRoutes, getAdminSections, routes, type AdminGroup } from '#lib/config';
	import { House, Search, Settings, User, type LucideIcon } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { UserNav } from '#lib/components/layout';
	import { adminPageNav } from './admin-nav';
	import { isNavPathActive } from './nav-active';
	import { shortcutsState } from '#lib/state/shortcuts.svelte.ts';
	import type { User as UserType, WorkspaceAccess, WorkspaceDestination } from '#lib/types';
	type NavPath =
		(typeof routes)[keyof typeof routes] | (typeof adminRoutes)[keyof typeof adminRoutes]['path'];

	interface Props {
		user: UserType | null | undefined;
		destinations?: WorkspaceDestination[] | null;
		workspace?: WorkspaceAccess;
		workspaceLabel?: string;
	}

	let { user, destinations = [], workspace, workspaceLabel }: Props = $props();

	const assistant = useAssistant();
	let links = $derived(workspaceLinks(workspace, page.url, assistant, page.data.view));
	let directory = $derived(
		getAdminSections(user).some((section) => section.pages.includes('workspaces'))
	);
	const sidebar = Sidebar.useSidebar();

	/** `exact` entries are active only on their own path, others also on the pages below it. */
	type NavItem = { title: () => string; path: NavPath; icon: LucideIcon; exact?: boolean };
	type NavSection = { group: AdminGroup; label: () => string; items: NavItem[] };

	const items: NavItem[] = [
		{
			title: () => (links.length ? m.nav_accountOverview() : m.nav_dashboard()),
			path: routes.dashboard,
			icon: House,
			exact: true
		},
		{ title: m.nav_profile, path: routes.profile, icon: User }
	];

	const settingsItem: NavItem = { title: m.nav_settings, path: routes.settings, icon: Settings };

	const sectionLabels: Record<AdminGroup, () => string> = {
		Accounts: m.nav_admin,
		Platform: m.nav_platform
	};

	let adminSections = $derived(
		getAdminSections(user).map((section): NavSection => ({
			group: section.group,
			label: sectionLabels[section.group],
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

	// Hash-only links use native scrolling and skip Kit's navigation hooks.
	function closeForAnchor(event: MouseEvent & { currentTarget: HTMLAnchorElement }) {
		if (
			!sidebar.openMobile ||
			event.defaultPrevented ||
			event.button !== 0 ||
			event.metaKey ||
			event.ctrlKey ||
			event.shiftKey ||
			event.altKey
		)
			return;
		const { hash, pathname, search } = event.currentTarget;
		if (!hash || pathname !== page.url.pathname || search !== page.url.search) return;
		sidebar.closeMobileThen(() => {
			const target = document.getElementById(hash.slice(1));
			if (!target) return;
			target.tabIndex = -1;
			target.focus();
			target.scrollIntoView();
		});
	}

	// Focus moves to the new page after the drawer restores focus to its trigger.
	beforeNavigate(({ willUnload }) => {
		if (!willUnload && sidebar.openMobile) sidebar.closeMobileThen(focusPage);
	});

	/** Dialogs opened from the drawer open after it closes, so they return focus to its trigger. */
	function openFromSidebar(open: () => void) {
		sidebar.closeMobileThen(open);
	}

	/**
	 * Rows as in docs/design/SPEC.md: about 40px (44px on touch), muted icons; the current page gets
	 * the neutral --sidebar-accent fill, a semibold label and the accent icon. No bar, no accent fill.
	 */
	const itemClass =
		'h-10 rounded-lg [&>svg]:text-muted-foreground data-[active=true]:font-semibold data-[active=true]:[&>svg]:text-primary';
	/** Icon buttons in the brand row: 44px squares, 32px in the rail for a fine pointer. */
	const headerButtonClass =
		'size-11 shrink-0 text-muted-foreground hover:bg-muted hover:text-foreground dark:hover:bg-muted group-data-[collapsible=icon]:size-8 group-data-[collapsible=icon]:pointer-coarse:size-11';
</script>

{#snippet navLink(item: NavItem)}
	<Sidebar.MenuItem>
		<Sidebar.MenuButton tooltipContent={item.title()} isActive={isActive(item)} class={itemClass}>
			{#snippet child({ props })}
				<a href={resolve(item.path)} aria-current={isActive(item) ? 'page' : undefined} {...props}>
					<item.icon />
					<span class="min-w-0 flex-1 truncate">{item.title()}</span>
				</a>
			{/snippet}
		</Sidebar.MenuButton>
	</Sidebar.MenuItem>
{/snippet}

<Sidebar.Root collapsible="icon">
	<!-- Brand, search and collapse share one row; in the collapsed rail they stack, so search and
	     expanding again stay in reach of the pointer as well as their shortcuts. -->
	<Sidebar.Header
		class="flex-row items-center gap-0.5 pt-[max(1rem,env(safe-area-inset-top,0px))] group-data-[collapsible=icon]:flex-col"
	>
		<Sidebar.Menu class="min-w-0 flex-1">
			<Sidebar.MenuItem>
				<Sidebar.MenuButton size="lg" class="hover:bg-transparent">
					{#snippet child({ props })}
						<a href={resolve(routes.dashboard)} {...props}>
							<span
								class="flex aspect-square size-8 shrink-0 items-center justify-center rounded-lg bg-sidebar-primary text-sidebar-primary-foreground"
							>
								<span aria-hidden="true">{m.app_name().charAt(0)}</span>
							</span>
							<span class="truncate font-semibold tracking-tight">{m.app_name()}</span>
						</a>
					{/snippet}
				</Sidebar.MenuButton>
			</Sidebar.MenuItem>
		</Sidebar.Menu>
		<Button
			variant="ghost"
			size="icon"
			class={headerButtonClass}
			aria-label={m.shortcuts_commandPalette()}
			onclick={() => openFromSidebar(() => (shortcutsState.isCommandPaletteOpen = true))}
		>
			<Search class="size-4" />
		</Button>
		<Sidebar.Trigger class={headerButtonClass} />
	</Sidebar.Header>
	<Sidebar.Content>
		{#if destinations === null || destinations.length || workspace || directory}
			<Sidebar.Group>
				<Sidebar.GroupContent>
					<Sidebar.Menu class="gap-0.5">
						<WorkspacePicker
							{destinations}
							{directory}
							{workspaceLabel}
							selected={workspace?.tenantId}
						/>
						{#each links as item (item.path)}
							<Sidebar.MenuItem>
								{#if item.panel && assistant}
									<Sidebar.MenuButton
										class={itemClass}
										tooltipContent={item.label()}
										aria-label={item.label()}
										aria-haspopup="dialog"
										aria-expanded={assistant.open}
										onclick={() => openFromSidebar(() => assistant.show())}
									>
										<item.icon aria-hidden="true" /><span>{item.label()}</span>
									</Sidebar.MenuButton>
								{:else}
									<Sidebar.MenuButton
										class={itemClass}
										tooltipContent={item.label()}
										isActive={item.active}
									>
										{#snippet child({ props })}
											<a
												{...props}
												href={resolve(item.path)}
												onclick={closeForAnchor}
												data-sveltekit-preload-data="false"
												aria-current={item.active ? 'page' : undefined}
											>
												<item.icon aria-hidden="true" /><span>{item.label()}</span>
											</a>
										{/snippet}
									</Sidebar.MenuButton>
								{/if}
							</Sidebar.MenuItem>
						{/each}
					</Sidebar.Menu>
				</Sidebar.GroupContent>
			</Sidebar.Group>
		{/if}
		<Sidebar.Group class={links.length ? 'pt-0' : undefined}>
			{#if links.length}
				<Sidebar.Separator class="mx-2 mb-2 data-[orientation=horizontal]:w-auto" />
				<Sidebar.GroupLabel>{m.nav_account()}</Sidebar.GroupLabel>
			{/if}
			<Sidebar.GroupContent>
				<Sidebar.Menu class="gap-0.5">
					{#each items as item (item.path)}
						{@render navLink(item)}
					{/each}
				</Sidebar.Menu>
			</Sidebar.GroupContent>
		</Sidebar.Group>
		<!-- Each admin section starts below a hairline, as in the study. -->
		{#each adminSections as section (section.group)}
			<Sidebar.Group class="pt-0">
				<Sidebar.Separator class="mx-2 mb-2 data-[orientation=horizontal]:w-auto" />
				<Sidebar.GroupLabel>{section.label()}</Sidebar.GroupLabel>
				<Sidebar.GroupContent>
					<Sidebar.Menu class="gap-0.5">
						{#each section.items as item (item.path)}
							{@render navLink(item)}
						{/each}
					</Sidebar.Menu>
				</Sidebar.GroupContent>
			</Sidebar.Group>
		{/each}
	</Sidebar.Content>
	<!-- Settings alone at the bottom, then the account: its menu holds email, language, theme,
	     keyboard shortcuts and log out. -->
	<Sidebar.Footer class="gap-1 border-t pt-3 pb-[max(1rem,env(safe-area-inset-bottom,0px))]">
		<Sidebar.Menu>
			{@render navLink(settingsItem)}
		</Sidebar.Menu>
		{#if user}
			<UserNav
				{user}
				variant="row"
				onOpenHelp={() => openFromSidebar(() => (shortcutsState.isHelpOpen = true))}
			/>
		{/if}
	</Sidebar.Footer>
</Sidebar.Root>
