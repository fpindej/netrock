<script lang="ts">
	import { ChevronRight } from '@lucide/svelte';
	import { TimelineContent } from '#lib/components/ui/timeline';
	import * as m from '#lib/paraglide/messages';
	import type { AuditEvent } from '#lib/types';
	import { formatAuditDate, getAuditActionLabel, getAuditDescription } from '#lib/utils/audit.ts';

	interface Props {
		event: AuditEvent;
		onclick: () => void;
		/** Adds who performed the event, for lists that span users (the audit log). */
		showActor?: boolean;
	}

	let { event, onclick, showActor = false }: Props = $props();
</script>

<!-- An audit trail row that opens the event detail. min-h-11 keeps a row without a description
     at the 44px touch target; the content stays top-aligned so the title lines up with the
     timeline dot however tall the row is. -->
<button
	type="button"
	class="flex min-h-11 w-full items-start gap-2 rounded-md px-2 py-1 text-start transition-colors hover:bg-muted/50"
	{onclick}
>
	<TimelineContent
		class="flex-1"
		title={getAuditActionLabel(event.action)}
		timestamp={formatAuditDate(event.createdAt, 'UTC')}
		description={getAuditDescription(event.action, event.metadata)}
	>
		{#if showActor}
			<!-- The full id is in the detail dialog. The last block tells rows apart: time-ordered
			     (version 7) ids share their leading blocks across users created close together. -->
			<p class="mt-1 truncate text-xs text-muted-foreground" title={event.userId ?? undefined}>
				{#if event.userId}
					{m.audit_log_actor({ id: event.userId.slice(-12) })}
				{:else}
					{m.audit_log_anonymousActor()}
				{/if}
			</p>
		{/if}
	</TimelineContent>
	<ChevronRight class="size-4 shrink-0 text-muted-foreground rtl:rotate-180" aria-hidden="true" />
</button>
