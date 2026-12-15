<script lang="ts">
	import { TimelineContent } from '#lib/components/ui/timeline/index.ts';
	import type { AuditEvent } from '#lib/types/index.ts';
	import { formatAuditDate, getAuditActionLabel, getAuditDescription } from '#lib/utils/audit.ts';

	interface Props {
		event: AuditEvent;
		onclick: () => void;
	}

	let { event, onclick }: Props = $props();
</script>

<!-- An audit trail row that opens the event detail. min-h-11 keeps a row without a description
     at the 44px touch target; the content stays top-aligned so the title lines up with the
     timeline dot however tall the row is. -->
<button
	type="button"
	class="flex min-h-11 w-full flex-col items-stretch justify-start rounded-md px-2 py-1 text-start transition-colors hover:bg-muted/50"
	{onclick}
>
	<TimelineContent
		title={getAuditActionLabel(event.action)}
		timestamp={formatAuditDate(event.createdAt)}
		description={getAuditDescription(event.action, event.metadata)}
	/>
</button>
