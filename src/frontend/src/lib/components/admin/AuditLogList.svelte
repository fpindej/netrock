<script lang="ts">
	import { focusPage } from '#lib/utils/navigation-focus.ts';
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
		/** Links actors and user targets to the user detail page (needs `platform.users.view`). */
		linkUsers: boolean;
	}

	let { events, filtered, linkUsers }: Props = $props();

	let selectedId = $state<string | null>(null);
	let selectedEvent = $derived(events.find((event) => event.id === selectedId) ?? null);
	let opener: HTMLElement | null = null;
	let dialogOpen = $state(false);

	$effect(() => {
		if (!selectedEvent && dialogOpen) {
			dialogOpen = false;
			focusPage();
		}
	});

	function openDetail(event: AuditEvent): void {
		opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
		selectedId = event.id;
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

{#if selectedEvent}
	<AuditEventDetailDialog
		event={selectedEvent}
		bind:open={dialogOpen}
		showActor
		{linkUsers}
		returnFocus={() => (opener?.isConnected ? opener.focus({ preventScroll: true }) : focusPage())}
	/>
{/if}
