<script lang="ts">
	import { destinationLabels } from './destination-labels';
	import { adminRoutes, routes } from '#lib/config';
	import { resolve } from '$app/paths';
	import { refreshAll } from '$app/navigation';
	import { Building2, Check, ChevronsUpDown, RefreshCw } from '@lucide/svelte';
	import * as Menu from '#lib/components/ui/dropdown-menu';
	import * as Sidebar from '#lib/components/ui/sidebar';
	import * as m from '#lib/paraglide/messages';
	import type { WorkspaceDestination } from '#lib/types';

	interface Props {
		destinations: WorkspaceDestination[] | null;
		selected?: string;
		workspaceLabel?: string;
		directory: boolean;
	}
	let { destinations, selected, workspaceLabel, directory }: Props = $props();
	const labels = $derived(destinationLabels(destinations ?? []));
	let current = $derived(destinations?.find((w) => w.tenantId === selected));
	const row =
		'h-10 rounded-lg [&>svg]:text-muted-foreground data-[active=true]:font-semibold data-[active=true]:[&>svg]:text-primary';
</script>

<Sidebar.MenuItem>
	{#if destinations === null}
		<Sidebar.MenuButton
			class={row}
			tooltipContent={m.workspace_failed()}
			aria-label={m.workspace_failed() + ' ' + m.workspace_reload()}
			onclick={() => refreshAll()}
		>
			<RefreshCw aria-hidden="true" /><span>{m.workspace_reload()}</span>
		</Sidebar.MenuButton>
	{:else if selected && current && !directory && destinations.length === 1}
		<div
			class="flex h-10 items-center gap-2 px-2 text-sm font-semibold group-data-[collapsible=icon]:justify-center"
			title={workspaceLabel}
		>
			<Building2 class="size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
			<span class="truncate group-data-[collapsible=icon]:sr-only">{workspaceLabel}</span>
		</div>
	{:else if !selected && destinations.length === 1}
		{@const only = destinations[0]!}
		<Sidebar.MenuButton class={row} tooltipContent={only.name}>
			{#snippet child({ props })}
				<a
					{...props}
					href={resolve(`t/${only.tenantId}`)}
					data-sveltekit-reload
					data-sveltekit-preload-data="false"
				>
					<Building2 aria-hidden="true" /><span>{only.name}</span>
				</a>
			{/snippet}
		</Sidebar.MenuButton>
	{:else}
		<Menu.Root>
			<Menu.Trigger>
				{#snippet child({ props })}
					<Sidebar.MenuButton
						{...props}
						class={row}
						tooltipContent={workspaceLabel ?? m.workspace_choose()}
						aria-label={workspaceLabel
							? m.workspace_choose() + ' · ' + workspaceLabel
							: directory
								? m.workspace_my()
								: m.workspace_title()}
					>
						<Building2 aria-hidden="true" />
						<span class="min-w-0 flex-1 truncate">
							{current?.name ??
								workspaceLabel ??
								(directory ? m.workspace_my() : m.workspace_title())}
						</span>
						{#if current && labels.get(current.tenantId)}
							<span
								class="max-w-20 truncate font-mono text-xs font-normal group-data-[collapsible=icon]:hidden"
							>
								{labels.get(current.tenantId)}
							</span>
						{/if}
						<ChevronsUpDown aria-hidden="true" class="group-data-[collapsible=icon]:hidden" />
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
								<span class="min-w-0 flex-1 wrap-anywhere">
									<bdi>{destination.name}</bdi>
									{#if labels.get(destination.tenantId)}
										<span class="block font-mono text-xs text-muted-foreground">
											{labels.get(destination.tenantId)}
										</span>
									{/if}
								</span>
								{#if active}<Check aria-hidden="true" />{/if}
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
