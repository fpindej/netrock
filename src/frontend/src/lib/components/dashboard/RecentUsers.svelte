<script lang="ts">
	import { resolve } from '$app/paths';
	import { UserRound } from '@lucide/svelte';
	import { getUserDisplayName } from '#lib/utils/users.ts';
	import { formatAuditDateFull } from '#lib/utils/audit.ts';
	import * as m from '#lib/paraglide/messages';
	import { formatEventTime } from './home-time';
	import type { DashboardResources } from './resources';

	interface Props {
		users: DashboardResources['users'];
	}
	let { users }: Props = $props();
	// The API sorts undated historic accounts last. They cannot establish recency.
	let recent = $derived(users.data?.items.filter((user) => user.createdAt) ?? []);
</script>

<h2 class="mb-3 font-semibold">{m.home_recentUsers()}</h2>
{#if users.status === 'ready'}
	{#if recent.length}
		<ul>
			{#each recent as user (user.id)}
				<li class="border-t border-border/60">
					<a
						href={resolve(`admin/users/${user.id}`)}
						class="flex min-h-16 items-center gap-3 py-3 text-sm hover:text-primary"
					>
						<span
							class="grid size-9 shrink-0 place-items-center rounded-full bg-muted text-primary"
						>
							<UserRound class="size-4" aria-hidden="true" />
						</span>
						<span class="min-w-0 flex-1 wrap-anywhere">
							<span class="font-medium">{getUserDisplayName(user)}</span>
							{#if user.firstName || user.lastName}<span
									class="mt-0.5 block text-xs text-muted-foreground"
								>
									{user.email}
								</span>{/if}
						</span>
						{#if user.createdAt}
							<time
								class="shrink-0 text-xs text-muted-foreground tabular-nums"
								datetime={user.createdAt}
								title={formatAuditDateFull(user.createdAt)}
							>
								{formatEventTime(user.createdAt)}
							</time>
						{/if}
					</a>
				</li>
			{/each}
		</ul>
	{:else}
		<p class="text-sm text-muted-foreground">{m.home_noRecentUsers()}</p>
	{/if}
{:else if users.status === 'failed'}
	<button class="min-h-11 text-sm text-primary" onclick={() => users.load()}>
		{m.error_tryAgain()}
	</button>
{:else}
	<p class="pending-indicator text-sm text-muted-foreground" role="status">{m.nav_loadingPage()}</p>
{/if}
