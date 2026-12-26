<script lang="ts">
	import { resolve } from '$app/paths';
	import { EmptyState } from '#lib/components/common';
	import { Badge } from '#lib/components/ui/badge';
	import * as Table from '#lib/components/ui/table';
	import * as Tooltip from '#lib/components/ui/tooltip';
	import { Users, ChevronRight, EyeOff } from '@lucide/svelte';
	import { getUserDisplayName } from '#lib/utils';
	import type { AdminUser } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		users: AdminUser[];
		piiMasked?: boolean;
	}

	let { users, piiMasked = false }: Props = $props();
</script>

<!-- eslint-disable svelte/no-navigation-without-resolve -- hrefs are pre-resolved using resolve() -->
{#snippet userLink(user: AdminUser)}
	<a
		href={resolve(`admin/users/${user.id}`)}
		class="block truncate text-sm font-medium after:absolute after:inset-0 after:content-[''] focus-visible:outline-none focus-visible:after:ring-2 focus-visible:after:ring-ring focus-visible:after:ring-inset"
	>
		{getUserDisplayName(user)}
	</a>
{/snippet}

{#if users.length === 0}
	<EmptyState icon={Users} message={m.admin_users_noResults()} />
{:else}
	<!-- Mobile: card list -->
	<div class="divide-y @min-[44rem]:hidden">
		{#each users as user (user.id)}
			<div class="relative flex items-center gap-3 p-4 transition-colors hover:bg-muted/50">
				<div class="min-w-0 flex-1">
					<div class="flex items-center gap-2">
						{@render userLink(user)}
						{#if user.isLockedOut}
							<Badge variant="destructive" class="shrink-0 text-xs">{m.admin_users_locked()}</Badge>
						{/if}
					</div>
					{#if getUserDisplayName(user) !== user.email}
						<p class="mt-0.5 truncate text-xs text-muted-foreground" class:italic={piiMasked}>
							{user.email}
						</p>
					{/if}
					{#if user.roles.length > 0}
						<div class="mt-1.5 flex flex-wrap gap-1">
							{#each user.roles as role (role)}
								<Badge
									variant="secondary"
									class="max-w-full text-xs wrap-anywhere whitespace-normal"
								>
									{role}
								</Badge>
							{/each}
						</div>
					{/if}
				</div>
				<ChevronRight class="h-4 w-4 shrink-0 text-muted-foreground" />
			</div>
		{/each}
	</div>

	<!-- Desktop: table -->
	<div class="hidden @min-[44rem]:block">
		<Table.Root>
			<Table.Header>
				<Table.Row class="bg-muted/40">
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						<span class="inline-flex items-center gap-1.5">
							{m.common_user()}
							{#if piiMasked}
								<Tooltip.Root>
									<Tooltip.Trigger
										aria-label={m.admin_pii_maskedTooltip()}
										class="-mx-3.5 -my-3 inline-flex size-11 items-center justify-center rounded-md"
									>
										<EyeOff class="h-3.5 w-3.5 text-muted-foreground/60" aria-hidden="true" />
									</Tooltip.Trigger>
									<Tooltip.Portal>
										<Tooltip.Content>
											{m.admin_pii_maskedTooltip()}
										</Tooltip.Content>
									</Tooltip.Portal>
								</Tooltip.Root>
							{/if}
						</span>
					</Table.Head>
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						{m.admin_users_roles()}
					</Table.Head>
					<Table.Head class="px-4 py-3 text-xs tracking-wide">
						{m.admin_users_status()}
					</Table.Head>
					<Table.Head class="w-10 px-4 py-3">
						<span class="sr-only">{m.admin_users_viewDetails()}</span>
					</Table.Head>
				</Table.Row>
			</Table.Header>
			<Table.Body>
				{#each users as user (user.id)}
					<Table.Row class="relative">
						<Table.Cell class="max-w-64 px-4 py-4">
							{@render userLink(user)}
							{#if getUserDisplayName(user) !== user.email}
								<span
									class="mt-1 block truncate text-xs text-muted-foreground"
									class:italic={piiMasked}
								>
									{user.email}
								</span>
							{/if}
						</Table.Cell>
						<Table.Cell class="px-4 py-3">
							<div class="flex flex-wrap gap-1">
								{#each user.roles as role (role)}
									<Badge
										variant="secondary"
										class="max-w-full text-xs wrap-anywhere whitespace-normal"
									>
										{role}
									</Badge>
								{:else}
									<span class="text-xs text-muted-foreground">&mdash;</span>
								{/each}
							</div>
						</Table.Cell>
						<Table.Cell class="px-4 py-3">
							{#if user.isLockedOut}
								<Badge variant="destructive" class="text-xs">{m.admin_users_locked()}</Badge>
							{:else}
								<Badge variant="outline" class="text-xs">{m.admin_users_active()}</Badge>
							{/if}
						</Table.Cell>
						<Table.Cell class="px-4 py-3 text-end">
							<ChevronRight class="h-4 w-4 text-muted-foreground" />
						</Table.Cell>
					</Table.Row>
				{/each}
			</Table.Body>
		</Table.Root>
	</div>
{/if}
