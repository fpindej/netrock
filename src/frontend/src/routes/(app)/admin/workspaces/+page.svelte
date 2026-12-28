<script lang="ts">
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { ChevronDown, Plus } from '@lucide/svelte';
	import { adminRoutes } from '#lib/config';
	import { destinationLabels } from '#lib/components/workspaces';
	import { EntityId, PageHeader } from '#lib/components/common';
	import { Pagination } from '#lib/components/admin';
	import { Button, buttonVariants } from '#lib/components/ui/button';
	import { Badge } from '#lib/components/ui/badge';
	import * as Card from '#lib/components/ui/card';
	import { formatAuditDateFull, hasPermission, Permissions } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';
	import WorkspaceSupportDialog from './WorkspaceSupportDialog.svelte';
	import WorkspaceStatusAction from './WorkspaceStatusAction.svelte';
	import WorkspaceOfferDialog from './WorkspaceOfferDialog.svelte';
	import type { WorkspaceEntry } from '#lib/types';

	let { data }: { data: PageData } = $props();
	const references = $derived(
		destinationLabels(data.catalog.items.map(({ id, name }) => ({ tenantId: id, name })))
	);
	const destinations = $derived(new Set(data.destinations?.map((item) => item.tenantId)));
	let canChoose = $derived(
		hasPermission(data.user, Permissions.Users.View) &&
			hasPermission(data.user, Permissions.Users.ViewPii)
	);
	let support = $state<{ entry: WorkspaceEntry | null; trigger: HTMLElement } | null>(null);
	function openSupport(event: MouseEvent, entry: WorkspaceEntry | null) {
		support = { entry, trigger: event.currentTarget as HTMLElement };
	}
	let dialog = $state<{
		actorId: string;
		entry: WorkspaceEntry | null;
		withdraw: boolean;
		trigger: HTMLElement;
	} | null>(null);
	function open(event: MouseEvent, entry: WorkspaceEntry | null, withdraw = false) {
		dialog = {
			actorId: data.user.id,
			entry,
			withdraw,
			trigger: event.currentTarget as HTMLElement
		};
	}

	// Discard the reviewed selection when a refreshed session loses access.
	$effect(() => {
		if (dialog && (dialog.actorId !== data.user.id || (!dialog.withdraw && !canChoose)))
			dialog = null;
	});
</script>

<svelte:head><title>{m.meta_titleTemplate({ title: m.workspace_title() })}</title></svelte:head>

<div class="workspace-canvas">
	<PageHeader
		title={m.workspace_title()}
		description={data.catalog.multiple
			? m.workspace_catalog_description()
			: m.workspace_catalog_single()}
	>
		{#snippet actions()}
			<Button variant="outline" onclick={(e) => openSupport(e, null)}>
				{m.workspace_support_review()}
			</Button>
			{#if data.catalog.multiple && canChoose}
				<Button onclick={(e) => open(e, null)}>
					<Plus aria-hidden="true" />{m.workspace_catalog_create()}
				</Button>
			{/if}
		{/snippet}
	</PageHeader>
	<Card.Root>
		<Card.Header>
			<Card.Title>{m.workspace_catalog_title({ count: data.catalog.totalCount })}</Card.Title>
			<Card.Description>{m.workspace_catalog_hint()}</Card.Description>
			<!-- The directory can't tell whether an owner is still eligible, so this explains every route once instead of per row. -->
			<details class="group text-sm">
				<summary
					class="flex min-h-11 w-fit max-w-full cursor-pointer list-none items-center gap-2 rounded-md font-medium text-primary outline-none hover:underline focus-visible:ring-2 focus-visible:ring-ring [&::-webkit-details-marker]:hidden"
				>
					<span class="min-w-0">{m.workspace_catalog_ownership_help()}</span>
					<ChevronDown
						aria-hidden="true"
						class="size-4 shrink-0 group-open:rotate-180 motion-safe:transition-disclosure"
					/>
				</summary>
				<dl class="grid max-w-prose gap-3 py-1">
					<div>
						<dt class="font-medium">{m.workspace_catalog_ownership_owner_title()}</dt>
						<dd class="text-muted-foreground">
							{m.workspace_catalog_ownership_owner({
								members: m.workspace_members(),
								offer: m.workspace_transfer_action(),
								home: m.nav_dashboard()
							})}
						</dd>
					</div>
					<div>
						<dt class="font-medium">{m.workspace_catalog_pending()}</dt>
						<dd class="text-muted-foreground">
							{m.workspace_catalog_ownership_first({ nominate: m.workspace_catalog_nominate() })}
						</dd>
					</div>
					<div>
						<dt class="font-medium">{m.workspace_catalog_ownership_recovery_title()}</dt>
						<dd class="text-muted-foreground">
							{m.workspace_catalog_ownership_recovery({
								recover: m.workspace_catalog_recover(),
								diagnostics: m.workspace_support_diagnostics(),
								frozen: m.workspace_support_frozen_label(),
								active: m.workspace_catalog_active()
							})}
						</dd>
					</div>
				</dl>
			</details>
		</Card.Header>
		<Card.Content class="space-y-5">
			<ul class="divide-y">
				{#each data.catalog.items as entry (entry.id)}
					{@const reference = references.get(entry.id)}
					<li class="flex flex-wrap items-center justify-between gap-3 py-4 first:pt-0 last:pb-0">
						<div class="min-w-0 space-y-1.5 text-sm">
							<div class="flex flex-wrap items-center gap-2">
								<h3 class="font-semibold wrap-anywhere">{entry.name}</h3>
								<Badge variant={entry.status === 'Active' ? 'successSoft' : 'secondary'}>
									{entry.status === 'Active'
										? m.workspace_catalog_active()
										: entry.status === 'Pending'
											? m.workspace_catalog_pending()
											: m.workspace_catalog_suspended()}
								</Badge>
							</div>
							{#if entry.offerExpiresAt}
								<p class="text-muted-foreground">
									{m.workspace_catalog_deadline({
										date: formatAuditDateFull(entry.offerExpiresAt, 'UTC')
									})}
								</p>
							{/if}
							<EntityId
								compact
								label={m.workspace_id()}
								value={entry.id}
								context={entry.name}
								{reference}
							/>
						</div>
						<div
							class="flex flex-wrap items-center gap-2"
							role="group"
							aria-label={reference ? entry.name + ' · ' + reference : entry.name}
						>
							{#if entry.status === 'Active' && destinations.has(entry.id)}
								<a
									class={buttonVariants({ variant: 'outline' })}
									href={resolve(`t/${entry.id}`)}
									data-sveltekit-reload
									data-sveltekit-preload-data="false"
								>
									{m.workspace_catalog_open()}
								</a>
							{:else if entry.status === 'Active' && data.destinations}
								<span class="text-sm text-muted-foreground">
									{m.workspace_membership_required()}
								</span>
							{/if}
							{#if entry.status !== 'Pending'}
								<Button variant="ghost" onclick={(e) => openSupport(e, entry)}>
									{m.workspace_support_diagnostics()}
								</Button>
								{#key entry.status + entry.name}
									<WorkspaceStatusAction {entry} />
								{/key}
							{/if}
							{#if canChoose}
								<Button variant="outline" onclick={(e) => open(e, entry)}>
									{entry.offerId
										? m.workspace_catalog_replace()
										: entry.status === 'Pending'
											? m.workspace_catalog_nominate()
											: m.workspace_catalog_recover()}
								</Button>
							{/if}
							{#if entry.offerId}
								<Button
									variant="ghost"
									class="text-destructive"
									onclick={(e) => open(e, entry, true)}
								>
									{m.workspace_catalog_withdraw()}
								</Button>
							{/if}
						</div>
					</li>
				{/each}
			</ul>
			<Pagination
				pageNumber={data.pageNumber}
				totalPages={Math.ceil(data.catalog.totalCount / data.pageSize)}
				onPageChange={(n) => void goto(resolve(`${adminRoutes.workspaces.path}?page=${n}`))}
			/>
		</Card.Content>
	</Card.Root>
</div>
{#if dialog}
	<WorkspaceOfferDialog {...dialog} onDismiss={() => (dialog = null)} />
{/if}
{#if support}
	{#key data.user.id}
		<WorkspaceSupportDialog
			{...support}
			actorId={data.user.id}
			onDismiss={() => (support = null)}
		/>
	{/key}
{/if}
