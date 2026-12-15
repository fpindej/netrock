<script lang="ts">
	import { AuditLoadMoreButton, EmptyState, LoadingSpinner } from '#lib/components/common/index.ts';
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Timeline, TimelineItem, TimelineContent } from '#lib/components/ui/timeline/index.ts';
	import { browserClient } from '#lib/api/client.ts';
	import { History } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import type { AuditEvent } from '#lib/types/index.ts';
	import {
		getAuditActionLabel,
		getAuditActionVariant,
		formatAuditDate,
		getAuditDescription
	} from '#lib/utils/audit.ts';

	let events = $state<AuditEvent[]>([]);
	let loading = $state(true);
	let loadingMore = $state(false);
	let hasMore = $state(false);
	let pageNumber = $state(1);

	const pageSize = 15;

	async function loadEvents(page: number, append: boolean = false): Promise<void> {
		if (append) {
			loadingMore = true;
		} else {
			loading = true;
		}

		const { data } = await browserClient.GET('/api/users/me/audit', {
			params: {
				query: { pageNumber: page, pageSize: pageSize }
			}
		});

		if (data) {
			const newEvents = data.items;
			if (append) {
				events = [...events, ...newEvents];
			} else {
				events = newEvents;
			}
			pageNumber = data.pageNumber;
			hasMore = data.hasNextPage;
		}

		loading = false;
		loadingMore = false;
	}

	function loadMore(): void {
		loadEvents(pageNumber + 1, true);
	}

	$effect(() => {
		loadEvents(1);
	});
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.settings_activityLog_title()}</Card.Title>
		<Card.Description>{m.settings_activityLog_description()}</Card.Description>
	</Card.Header>
	<Card.Content>
		{#if loading}
			<LoadingSpinner />
		{:else if events.length === 0}
			<EmptyState icon={History} message={m.settings_activityLog_empty()} />
		{:else}
			<Timeline>
				{#each events as event, i (event.id)}
					<TimelineItem
						variant={getAuditActionVariant(event.action)}
						isLast={i === events.length - 1 && !hasMore}
					>
						<TimelineContent
							title={getAuditActionLabel(event.action)}
							timestamp={formatAuditDate(event.createdAt)}
							description={getAuditDescription(event.action, event.metadata)}
						/>
					</TimelineItem>
				{/each}
			</Timeline>

			{#if hasMore}
				<AuditLoadMoreButton loading={loadingMore} onclick={loadMore} />
			{/if}
		{/if}
	</Card.Content>
</Card.Root>
