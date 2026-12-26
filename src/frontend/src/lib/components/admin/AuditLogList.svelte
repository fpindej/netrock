<script lang="ts">
	import { EmptyState } from '#lib/components/common';
	import { Timeline, TimelineItem } from '#lib/components/ui/timeline';
	import { History, SearchX } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { AuditEvent } from '#lib/types';
	import { getAuditActionVariant } from '#lib/utils/audit.ts';
	import AuditEventButton from './AuditEventButton.svelte';
	import AuditEventDetailDialog from './AuditEventDetailDialog.svelte';

	interface Props {
		/** The events of the current page, newest first. */
		events: AuditEvent[];
		/** Whether filters are set, which picks the empty-state message. */
		filtered: boolean;
		/** Links actors and user targets to the user detail page (needs `users.view`). */
		linkUsers: boolean;
	}

	let { events, filtered, linkUsers }: Props = $props();

	let selectedEvent = $state<AuditEvent | null>(null);
	let dialogOpen = $state(false);

	function openDetail(event: AuditEvent): void {
		selectedEvent = event;
		dialogOpen = true;
	}
</script>

{#if events.length === 0}
	<EmptyState
		icon={filtered ? SearchX : History}
		message={filtered ? m.audit_log_noMatches() : m.audit_log_empty()}
	/>
{:else}
	<Timeline>
		{#each events as event, i (event.id)}
			<TimelineItem variant={getAuditActionVariant(event.action)} isLast={i === events.length - 1}>
				<AuditEventButton {event} showActor onclick={() => openDetail(event)} />
			</TimelineItem>
		{/each}
	</Timeline>
{/if}

<AuditEventDetailDialog event={selectedEvent} bind:open={dialogOpen} showActor {linkUsers} />
