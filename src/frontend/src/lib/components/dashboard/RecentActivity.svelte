<script lang="ts">
	import * as m from '#lib/paraglide/messages';
	import { formatAuditDateFull, getAuditActionLabel } from '#lib/utils/audit.ts';
	import { formatEventTime } from './home-time';
	import type { DashboardResources } from './resources';
	interface Props {
		activity: DashboardResources['myActivity'];
		shared: boolean;
	}
	let { activity, shared }: Props = $props();
	$effect(() => activity.ensure());
</script>

<h2 class="mb-3 font-semibold">{shared ? m.home_recent() : m.home_personal()}</h2>
{#if activity.status === 'ready' && activity.data}
	<ul>
		{#each activity.data.items as event (event.id)}
			<li
				class="flex min-h-13 items-center justify-between gap-3 border-t border-border/60 py-3 text-sm"
			>
				<span class="min-w-0 wrap-anywhere">{getAuditActionLabel(event.action)}</span>
				<time
					class="shrink-0 text-xs text-muted-foreground tabular-nums"
					datetime={event.createdAt}
					title={formatAuditDateFull(event.createdAt)}
				>
					{formatEventTime(event.createdAt)}
				</time>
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
