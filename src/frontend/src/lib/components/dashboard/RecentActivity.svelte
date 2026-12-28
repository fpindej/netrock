<script lang="ts">
	import { groupActivity } from './overview';
	import { ChevronDown, LogIn, Activity } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { formatAuditDateFull, getAuditActionLabel } from '#lib/utils/audit.ts';
	import { formatEventTime } from './home-time';
	import type { DashboardResources } from './resources';
	interface Props {
		activity: DashboardResources['myActivity'];
		shared: boolean;
		userId: string;
	}
	let { activity, shared, userId }: Props = $props();
	$effect(() => activity.ensure());
</script>

<h2 class="mb-3 font-semibold">{shared ? m.home_recent() : m.home_personal()}</h2>
{#if activity.status === 'ready' && activity.data}
	<ul>
		{#each groupActivity(activity.data.items) as { event, times } (event.id)}
			{@const Icon = event.action === 'LoginSuccess' ? LogIn : Activity}
			{@const actor =
				event.userId === userId
					? m.home_self()
					: event.userId
						? m.audit_log_actor({ id: event.userId.slice(-12) })
						: m.audit_log_anonymousActor()}
			<li class="border-t border-border/60 text-sm">
				{#snippet row()}
					<span class="grid size-9 shrink-0 place-items-center rounded-full bg-muted text-primary">
						<Icon class="size-4" aria-hidden="true" />
					</span>
					<span class="min-w-0 flex-1 wrap-anywhere">
						<span class="font-medium">
							{times.length > 1
								? m.home_signIns({ count: times.length })
								: getAuditActionLabel(event.action)}
						</span>
						{#if shared}<span class="mt-0.5 block text-xs text-muted-foreground">{actor}</span>{/if}
					</span>
					<time
						class="shrink-0 text-xs text-muted-foreground tabular-nums"
						datetime={event.createdAt}
						title={formatAuditDateFull(event.createdAt)}
					>
						{formatEventTime(event.createdAt)}
					</time>
				{/snippet}
				{#if times.length > 1}
					<details class="group">
						<summary
							class="flex min-h-16 cursor-pointer list-none items-center gap-3 py-3 [&::-webkit-details-marker]:hidden"
						>
							{@render row()}<ChevronDown
								aria-hidden="true"
								class="size-4 text-muted-foreground group-open:rotate-180 motion-safe:transition-disclosure"
							/>
						</summary>
						<ul
							class="grid grid-cols-2 gap-2 ps-12 pb-4 text-xs text-muted-foreground tabular-nums sm:grid-cols-3"
						>
							{#each times as time, index (index)}<li>
									<time datetime={time}>{formatEventTime(time)}</time>
								</li>{/each}
						</ul>
					</details>
				{:else}<div class="flex min-h-16 items-center gap-3 py-3">{@render row()}</div>{/if}
			</li>
		{/each}
	</ul>
{:else if activity.status === 'failed' || activity.status === 'unavailable'}
	<p class="text-sm text-muted-foreground">{m.settings_activityLog_loadError()}</p>
	{#if activity.status === 'failed'}<button
			class="min-h-11 text-sm text-primary"
			onclick={() => activity.load()}
		>
			{m.error_tryAgain()}
		</button>{/if}
{:else if activity.status === 'empty'}
	<p class="text-sm text-muted-foreground">{m.home_empty()}</p>
{:else}
	<p class="text-sm text-muted-foreground" role="status">{m.audit_timeline_loading()}</p>
{/if}
