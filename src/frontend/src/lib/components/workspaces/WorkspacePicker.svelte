<script lang="ts">
	import { destinationLabels, headerName, headerReference } from './destination-labels';
	import { adminRoutes, routes } from '#lib/config';
	import { resolve } from '$app/paths';
	import { refreshAll } from '$app/navigation';
	import { ChevronDown, RefreshCw } from '@lucide/svelte';
	import WorkspaceChoice from './WorkspaceChoice.svelte';

	import * as Menu from '#lib/components/ui/dropdown-menu';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import * as m from '#lib/paraglide/messages';
	import type { WorkspaceDestination } from '#lib/types';

	interface Props {
		destinations: WorkspaceDestination[] | null;
		selected?: string;
		workspaceLabel?: string;
		directory: boolean;
		onsearch: () => void;
	}
	let { destinations, selected, workspaceLabel, directory, onsearch }: Props = $props();
	// A hidden tooltip on the drawer’s first focusable control would consume Escape.
	const sidebar = Sidebar.useSidebar();
	const labels = $derived(destinationLabels(destinations ?? []));
	let current = $derived(destinations?.find((w) => w.tenantId === selected));
	const button = 'gap-1.5 rounded-lg px-1.5';
	const label = $derived(
		workspaceLabel
			? m.workspace_choose() + ' · ' + workspaceLabel
			: directory
				? m.workspace_my()
				: m.workspace_title()
	);
	const title = $derived(
		current && workspaceLabel
			? headerName(current.name, m.app_name(), destinations ?? [])
			: (workspaceLabel ?? (directory ? m.workspace_my() : m.workspace_title()))
	);
	const reference = $derived(current && headerReference(current.tenantId, labels));
</script>

{#snippet brand(accessibleName: string, subtitle?: string, dropdown = false, retry = false)}
	<span class="sr-only">{accessibleName}</span>
	<span
		class="flex size-8 shrink-0 items-center justify-center rounded-lg bg-sidebar-primary font-semibold text-sidebar-primary-foreground"
		aria-hidden="true"
	>
		{m.app_name().charAt(0)}
	</span>
	<span aria-hidden="true" class="min-w-0 flex-1 group-data-[collapsible=icon]:hidden">
		<span
			class={subtitle
				? 'block truncate text-xs leading-4 text-muted-foreground'
				: 'block truncate font-semibold tracking-tight'}
		>
			{m.app_name()}
		</span>
		{#if subtitle}
			<span class="flex min-w-0 items-baseline gap-1 leading-5 font-semibold">
				<bdi class="truncate">{subtitle}</bdi>
				{#if reference}
					<span
						class="max-w-12 shrink-0 truncate font-mono text-xs font-normal text-muted-foreground"
					>
						{reference}
					</span>
				{/if}
			</span>
		{/if}
	</span>
	{#if dropdown}<ChevronDown
			aria-hidden="true"
			class="text-muted-foreground group-data-[collapsible=icon]:hidden"
		/>
	{:else if retry}<RefreshCw
			aria-hidden="true"
			class="text-muted-foreground group-data-[collapsible=icon]:hidden"
		/>{/if}
{/snippet}

<Sidebar.MenuItem>
	{#if destinations === null}
		<Sidebar.MenuButton
			size="lg"
			class={button}
			tooltipContent={sidebar.isMobile ? undefined : m.workspace_failed()}
			onclick={() => refreshAll()}
		>
			{@render brand(
				m.workspace_failed() + ' ' + m.workspace_reload(),
				m.workspace_reload(),
				false,
				true
			)}
		</Sidebar.MenuButton>
	{:else if !directory && !destinations.length && !selected}
		<Sidebar.MenuButton
			size="lg"
			class={button}
			tooltipContent={sidebar.isMobile ? undefined : m.app_name()}
		>
			{#snippet child({ props })}
				<a {...props} href={resolve(routes.dashboard)}>
					{@render brand(m.app_name())}
				</a>
			{/snippet}
		</Sidebar.MenuButton>
	{:else if destinations.length === 1 && (!selected || (current && !directory))}
		{@const only = destinations[0]!}
		{@const name = workspaceLabel ?? only.name}
		<Sidebar.MenuButton
			size="lg"
			class={button}
			tooltipContent={sidebar.isMobile ? undefined : name}
		>
			{#snippet child({ props })}
				<a
					{...props}
					href={resolve(`t/${only.tenantId}`)}
					title={name}
					data-sveltekit-reload={only.isSingleWorkspace ? undefined : true}
					data-sveltekit-preload-data="false"
				>
					{@render brand(
						name,
						only.isSingleWorkspace && only.name === m.app_name()
							? undefined
							: headerName(only.name, m.app_name(), destinations)
					)}
				</a>
			{/snippet}
		</Sidebar.MenuButton>
	{:else if destinations.length > 8}
		<Sidebar.MenuButton
			size="lg"
			class={button}
			tooltipContent={sidebar.isMobile ? undefined : label}
			title={label}
			aria-haspopup="dialog"
			onclick={onsearch}
		>
			{@render brand(label, title, true)}
		</Sidebar.MenuButton>
	{:else}
		<Menu.Root>
			<Menu.Trigger>
				{#snippet child({ props })}
					<Sidebar.MenuButton
						{...props}
						size="lg"
						class={button}
						tooltipContent={sidebar.isMobile ? undefined : label}
						title={label}
					>
						{@render brand(label, title, true)}
					</Sidebar.MenuButton>
				{/snippet}
			</Menu.Trigger>
			<Menu.Content align="start" class="w-72 max-w-[calc(100vw-2rem)]">
				<Menu.Label>{directory ? m.workspace_my() : m.workspace_choose()}</Menu.Label>
				{#each destinations as destination (destination.tenantId)}
					{@const active = destination.tenantId === selected}
					<Menu.Item>
						{#snippet child({ props })}
							<a
								{...props}
								href={resolve(`t/${destination.tenantId}`)}
								data-sveltekit-reload
								data-sveltekit-preload-data="false"
								aria-current={active ? 'page' : undefined}
							>
								<WorkspaceChoice
									{destination}
									reference={labels.get(destination.tenantId)}
									{active}
								/>
							</a>
						{/snippet}
					</Menu.Item>
				{/each}
				{#if directory}
					{#if destinations.length}
						<Menu.Separator />
					{:else}
						<p class="px-2 py-1.5 text-sm text-muted-foreground">{m.workspace_join_hint()}</p>
						<Menu.Item>
							{#snippet child({ props })}
								<a {...props} href={resolve(routes.dashboard)}>{m.workspace_check_invites()}</a>
							{/snippet}
						</Menu.Item>
					{/if}
					<Menu.Item>
						{#snippet child({ props })}
							<a {...props} href={resolve(adminRoutes.workspaces.path)}>
								{m.nav_workspaceDirectory()}
							</a>
						{/snippet}
					</Menu.Item>
				{/if}
			</Menu.Content>
		</Menu.Root>
	{/if}
</Sidebar.MenuItem>
