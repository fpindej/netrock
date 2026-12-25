<script lang="ts">
	import { AuditLoadMoreButton, EmptyState, LoadingSpinner } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import { Timeline, TimelineItem, TimelineContent } from '#lib/components/ui/timeline';
	import { browserClient } from '#lib/api/client.ts';
	import { createAuditTimeline } from '#lib/state';
	import { History, TriangleAlert } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import {
		getAuditActionLabel,
		getAuditActionVariant,
		formatAuditDate,
		getAuditDescription
	} from '#lib/utils/audit.ts';

	const pageSize = 15;

	const timeline = createAuditTimeline((pageNumber) =>
		browserClient.GET('/api/users/me/audit', { params: { query: { pageNumber, pageSize } } })
	);

	$effect(() => {
		void timeline.load();
		return timeline.reset;
	});
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.settings_activityLog_title()}</Card.Title>
		<Card.Description>{m.settings_activityLog_description()}</Card.Description>
	</Card.Header>
	<Card.Content>
		{#if timeline.loading}
			<LoadingSpinner />
		{:else if timeline.failure}
			<EmptyState icon={TriangleAlert} message={m.settings_activityLog_loadError()}>
				{#snippet action()}
					<Button variant="outline" class="min-h-11" onclick={timeline.load}>
						{m.audit_timeline_retry()}
					</Button>
				{/snippet}
			</EmptyState>
		{:else if timeline.events.length === 0}
			<EmptyState icon={History} message={m.settings_activityLog_empty()} />
		{:else}
			<Timeline>
				{#each timeline.events as event, i (event.id)}
					<TimelineItem
						variant={getAuditActionVariant(event.action)}
						isLast={i === timeline.events.length - 1 && !timeline.hasMore}
					>
						<TimelineContent
							title={getAuditActionLabel(event.action)}
							timestamp={formatAuditDate(event.createdAt)}
							description={getAuditDescription(event.action, event.metadata)}
						/>
					</TimelineItem>
				{/each}
			</Timeline>

			{#if timeline.hasMore}
				<AuditLoadMoreButton loading={timeline.loadingMore} onclick={timeline.loadMore} />
			{/if}
		{/if}
	</Card.Content>
</Card.Root>
