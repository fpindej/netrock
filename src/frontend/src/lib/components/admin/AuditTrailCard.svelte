<script lang="ts">
	import { EmptyState, LoadingSpinner } from '$lib/components/common';
	import * as Card from '$lib/components/ui/card';
	import * as Dialog from '$lib/components/ui/dialog';
	import { Badge } from '$lib/components/ui/badge';
	import { Button } from '$lib/components/ui/button';
	import { Timeline, TimelineItem, TimelineContent } from '$lib/components/ui/timeline';
	import { browserClient, getErrorCode } from '$lib/api';
	import { History, Lock, TriangleAlert, UserX } from '@lucide/svelte';
	import * as m from '$lib/paraglide/messages';
	import type { AuditEvent } from '$lib/types';
	import {
		getAuditActionLabel,
		getAuditActionVariant,
		formatAuditDate,
		formatAuditDateFull,
		getAuditDescription
	} from '$lib/utils/audit';
	import {
		getAuditTrailRestriction,
		isAuditTrailLoadFailure,
		type AuditTrailRestriction
	} from '$lib/utils/roles';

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

	let events = $state<AuditEvent[]>([]);
	let loading = $state(true);
	let forbidden = $state(false);
	/** The error `code` of the 403 that set `forbidden`; it only picks the restricted message. */
	let forbiddenCode = $state<string | null>(null);
	let notFound = $state(false);
	let loadFailed = $state(false);
	let restriction = $derived.by((): AuditTrailRestriction | null => {
		// A skipped fetch is always the rank case: the server's canViewAuditTrail only denies on rank
		if (!canView) return 'rank';
		return forbidden ? getAuditTrailRestriction(forbiddenCode) : null;
	});
	let loadingMore = $state(false);
	let hasMore = $state(false);
	let pageNumber = $state(1);
	let selectedEvent = $state<AuditEvent | null>(null);
	let dialogOpen = $state(false);

	const pageSize = 15;

	async function loadEvents(page: number, append: boolean = false): Promise<void> {
		if (append) {
			loadingMore = true;
		} else {
			loading = true;
			// A fresh load must not show the previous user's outcome or events, neither while it
			// is in flight nor after it fails. Write-only here: this runs synchronously inside
			// the $effect, so reading these would make them dependencies and re-trigger the fetch.
			forbidden = false;
			forbiddenCode = null;
			notFound = false;
			loadFailed = false;
			events = [];
		}

		const { data, error, response } = await browserClient.GET('/api/v1/admin/users/{id}/audit', {
			params: {
				path: { id: userId },
				query: { pageNumber: page, pageSize: pageSize }
			}
		});

		// Any 403 shows the restricted state; its code only picks the message
		forbidden = response.status === 403;
		forbiddenCode = response.status === 403 ? getErrorCode(error) : null;
		// The user was deleted after the page loaded (unknown ids never reach this card)
		notFound = response.status === 404;
		// Any other failure is reported, never shown as an empty trail. A failed "show older"
		// request keeps the events already shown, and its button stays available to retry.
		loadFailed = !append && isAuditTrailLoadFailure(response.status);

		if (data) {
			const newEvents = (data.items as AuditEvent[]) ?? [];
			if (append) {
				events = [...events, ...newEvents];
			} else {
				events = newEvents;
			}
			pageNumber = data.pageNumber ?? 1;
			hasMore = data.hasNextPage ?? false;
		}

		loading = false;
		loadingMore = false;
	}

	function loadMore(): void {
		loadEvents(pageNumber + 1, true);
	}

	function openDetail(event: AuditEvent): void {
		selectedEvent = event;
		dialogOpen = true;
	}

	function formatMetadata(metadata: string | null | undefined): string | null {
		if (!metadata) return null;
		try {
			const parsed = JSON.parse(metadata);
			return JSON.stringify(parsed, null, 2);
		} catch {
			return metadata;
		}
	}

	$effect(() => {
		// loadEvents reads userId synchronously (in params), so $effect tracks it automatically.
		if (canView) loadEvents(1);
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
		{:else if loading}
			<LoadingSpinner />
		{:else if notFound}
			<EmptyState icon={UserX} message={m.audit_trail_notFound()} />
		{:else if loadFailed}
			<EmptyState icon={TriangleAlert} message={m.audit_trail_loadError()} />
		{:else if events.length === 0}
			<EmptyState icon={History} message={m.audit_trail_empty()} />
		{:else}
			<Timeline>
				{#each events as event, i (event.id)}
					<TimelineItem
						variant={getAuditActionVariant(event.action)}
						isLast={i === events.length - 1 && !hasMore}
					>
						<button
							type="button"
							class="w-full rounded-md px-2 py-1 text-start transition-colors hover:bg-muted/50"
							onclick={() => openDetail(event)}
						>
							<TimelineContent
								title={getAuditActionLabel(event.action)}
								timestamp={formatAuditDate(event.createdAt)}
								description={getAuditDescription(event.action, event.metadata)}
							/>
						</button>
					</TimelineItem>
				{/each}
			</Timeline>

			{#if hasMore}
				<div class="mt-4 flex justify-center">
					<Button variant="outline" size="sm" onclick={loadMore} disabled={loadingMore}>
						{loadingMore ? m.audit_timeline_loading() : m.audit_timeline_loadMore()}
					</Button>
				</div>
			{/if}
		{/if}
	</Card.Content>
</Card.Root>

<Dialog.Root bind:open={dialogOpen}>
	<Dialog.Content class="max-w-md">
		<Dialog.Header>
			<Dialog.Title>{m.audit_detail_title()}</Dialog.Title>
		</Dialog.Header>

		{#if selectedEvent}
			<div class="space-y-4">
				<div class="flex items-center justify-between">
					<span class="text-sm text-muted-foreground">{m.audit_detail_action()}</span>
					<Badge variant={getAuditActionVariant(selectedEvent.action)}>
						{getAuditActionLabel(selectedEvent.action)}
					</Badge>
				</div>

				<div class="flex items-center justify-between">
					<span class="text-sm text-muted-foreground">{m.audit_detail_timestamp()}</span>
					<span class="text-sm">{formatAuditDateFull(selectedEvent.createdAt)}</span>
				</div>

				{#if selectedEvent.targetEntityType}
					<div class="flex items-center justify-between">
						<span class="text-sm text-muted-foreground">{m.audit_detail_targetType()}</span>
						<span class="text-sm">{selectedEvent.targetEntityType}</span>
					</div>
				{/if}

				{#if selectedEvent.targetEntityId}
					<div class="flex items-center justify-between">
						<span class="text-sm text-muted-foreground">{m.audit_detail_targetId()}</span>
						<span class="font-mono text-xs">{selectedEvent.targetEntityId}</span>
					</div>
				{/if}

				{#if selectedEvent.metadata}
					<div>
						<span class="text-sm text-muted-foreground">{m.audit_detail_metadata()}</span>
						<pre class="mt-1 overflow-x-auto rounded-md bg-muted p-2 text-xs">{formatMetadata(
								selectedEvent.metadata
							)}</pre>
					</div>
				{/if}

				<div class="flex items-center justify-between border-t pt-4">
					<span class="text-sm text-muted-foreground">{m.audit_detail_eventId()}</span>
					<span class="font-mono text-xs">{selectedEvent.id}</span>
				</div>
			</div>
		{/if}
	</Dialog.Content>
</Dialog.Root>
