<script lang="ts">
	import type { AuditEvent } from '#lib/types';
	import {
		formatAuditDateFull,
		getAuditActionLabel,
		getAuditActionVariant
	} from '#lib/utils/audit.ts';
	import { cn } from '#lib/utils';
	import { formatEventTime } from './event-time';

	interface Props {
		events: AuditEvent[];
	}

	let { events }: Props = $props();

	const dotClass = {
		default: 'bg-muted-foreground/50',
		success: 'bg-success',
		destructive: 'bg-destructive',
		warning: 'bg-warning'
	} as const;
</script>

<ul class="divide-y">
	{#each events as event (event.id)}
		<li class="flex min-h-11 items-center gap-3 py-2 first:pt-0 last:pb-0">
			<span
				aria-hidden="true"
				class={cn('size-2 shrink-0 rounded-full', dotClass[getAuditActionVariant(event.action)])}
			></span>
			<span class="min-w-0 flex-1 truncate text-sm" title={getAuditActionLabel(event.action)}>
				{getAuditActionLabel(event.action)}
			</span>
			<time
				datetime={event.createdAt}
				title={formatAuditDateFull(event.createdAt)}
				class="shrink-0 text-xs text-muted-foreground tabular-nums"
			>
				{formatEventTime(event.createdAt)}
			</time>
		</li>
	{/each}
</ul>
