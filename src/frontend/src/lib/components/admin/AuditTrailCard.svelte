<script lang="ts">
	import { AuditLoadMoreButton, EmptyState, LoadingSpinner } from '#lib/components/common';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Timeline, TimelineItem } from '#lib/components/ui/timeline';
	import { browserClient } from '#lib/api';
	import { createAuditTimeline } from '#lib/state';
	import { History, Lock, TriangleAlert, UserX } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import type { AuditEvent } from '#lib/types';
	import { getAuditActionVariant } from '#lib/utils/audit.ts';
	import { getAuditTrailRestriction, type AuditTrailRestriction } from '#lib/utils/roles.ts';
	import AuditEventButton from './AuditEventButton.svelte';
	import AuditEventDetailDialog from './AuditEventDetailDialog.svelte';

	interface Props {
		userId: string;
		/**
		 * Whether the caller may view this user's trail, from the server's `canViewAuditTrail`
		 * (self or strictly higher rank). When false the fetch is skipped and the restricted
		 * state is shown; when the flag is unknown, pass true and the server's 403 decides.
		 */
		canView?: boolean;
	}

	let { userId, canView = true }: Props = $props();

	const restrictionMessages: Record<AuditTrailRestriction, () => string> = {
		rank: m.audit_trail_restricted,
		permission: m.audit_trail_noPermission
	};

	const pageSize = 15;

	const timeline = createAuditTimeline((pageNumber) =>
		browserClient.GET('/api/v1/admin/users/{id}/audit', {
			params: { path: { id: userId }, query: { pageNumber, pageSize } }
		})
	);

	let restriction = $derived.by((): AuditTrailRestriction | null => {
		// A skipped fetch is always the rank case: the server's canViewAuditTrail only denies on rank
		if (!canView) return 'rank';
		// Any 403 shows the restricted state; its code only picks the message
		return timeline.failure?.kind === 'forbidden'
			? getAuditTrailRestriction(timeline.failure.code)
			: null;
	});
	let selectedId = $state<string | null>(null);
	let selectedEvent = $derived(
		canView ? (timeline.events.find((event) => event.id === selectedId) ?? null) : null
	);
	let dialogOpen = $state(false);

	function openDetail(event: AuditEvent): void {
		selectedId = event.id;
		dialogOpen = true;
	}

	$effect(() => {
		if (!canView) return;
		// Reads userId synchronously, so another user's id reloads the trail
		void timeline.load();
		return timeline.reset;
	});

	$effect(() => {
		// The dialog must not outlive the trail it was opened from
		if (!selectedEvent) {
			dialogOpen = false;
			selectedId = null;
		}
	});
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.audit_trail_title()}</Card.Title>
		<Card.Description>{m.audit_trail_description()}</Card.Description>
	</Card.Header>
	<Card.Content>
		{#if restriction}
			<EmptyState icon={Lock} message={restrictionMessages[restriction]()} />
		{:else if timeline.loading}
			<LoadingSpinner />
		{:else if timeline.failure?.kind === 'notFound'}
			<EmptyState icon={UserX} message={m.audit_trail_notFound()} />
		{:else if timeline.failure}
			<EmptyState icon={TriangleAlert} message={m.audit_trail_loadError()}>
				{#snippet action()}
					<Button variant="outline" class="min-h-11" onclick={timeline.load}>
						{m.audit_timeline_retry()}
					</Button>
				{/snippet}
			</EmptyState>
		{:else if timeline.events.length === 0}
			<EmptyState icon={History} message={m.audit_trail_empty()} />
		{:else}
			<Timeline>
				{#each timeline.events as event, i (event.id)}
					<TimelineItem
						variant={getAuditActionVariant(event.action)}
						isLast={i === timeline.events.length - 1 && !timeline.hasMore}
					>
						<AuditEventButton {event} onclick={() => openDetail(event)} />
					</TimelineItem>
				{/each}
			</Timeline>

			{#if timeline.hasMore}
				<AuditLoadMoreButton loading={timeline.loadingMore} onclick={timeline.loadMore} />
			{/if}
		{/if}
	</Card.Content>
</Card.Root>

<AuditEventDetailDialog event={selectedEvent} bind:open={dialogOpen} />
