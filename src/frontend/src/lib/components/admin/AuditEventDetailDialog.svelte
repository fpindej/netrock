<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import { resolve } from '$app/paths';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Badge } from '#lib/components/ui/badge';
	import * as m from '#lib/paraglide/messages';
	import type { AuditEvent } from '#lib/types';
	import {
		getAuditActionLabel,
		getAuditActionVariant,
		getAuditTargetTypeLabel,
		formatAuditDateFull
	} from '#lib/utils/audit.ts';

	interface Props {
		/** The event shown; the dialog renders nothing inside while it is null. */
		event: AuditEvent | null;
		open: boolean;
		/**
		 * Shows who performed the event. A single user's trail leaves it out, since the trail is
		 * already about that user; the audit log across all users needs it.
		 */
		showActor?: boolean;
		/** Links the actor and a user target to the user detail page (needs `platform.users.view`). */
		linkUsers?: boolean;
		returnFocus?: () => void;
	}

	let {
		event,
		open = $bindable(),
		showActor = false,
		linkUsers = false,
		returnFocus
	}: Props = $props();

	const row =
		'flex flex-col items-start gap-1 sm:flex-row sm:items-center sm:justify-between sm:gap-4';

	function formatMetadata(metadata: string): string {
		try {
			return JSON.stringify(JSON.parse(metadata), null, 2);
		} catch {
			return metadata;
		}
	}
</script>

{#snippet userId(id: string, label: string)}
	<div class="flex min-w-0 flex-wrap items-center gap-x-2 sm:justify-end">
		<EntityId value={id} {label} />
		{#if linkUsers}
			<a
				href={resolve(`admin/users/${id}`)}
				class="inline-flex min-h-11 items-center text-xs text-primary underline underline-offset-4 hover:decoration-2"
				aria-label={`${m.audit_detail_openUser()}: ${id}`}
			>
				{m.audit_detail_openUser()}
			</a>
		{/if}
	</div>
{/snippet}

<Dialog.Root bind:open>
	<Dialog.Content
		class="sm:max-w-lg"
		onCloseAutoFocus={(event) => {
			if (returnFocus) {
				event.preventDefault();
				returnFocus();
			}
		}}
	>
		<Dialog.Header>
			<Dialog.Title>{m.audit_detail_title()}</Dialog.Title>
		</Dialog.Header>

		{#if event}
			<div class="min-w-0 space-y-4 wrap-anywhere">
				<div class={row}>
					<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_action()}</span>
					<Badge class="max-w-full whitespace-normal" variant={getAuditActionVariant(event.action)}>
						{getAuditActionLabel(event.action)}
					</Badge>
				</div>

				<div class={row}>
					<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_timestamp()}</span>
					<span class="text-sm">{formatAuditDateFull(event.createdAt, 'UTC')}</span>
				</div>

				{#if showActor}
					<div class={row}>
						<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_actor()}</span>
						{#if event.userId}
							{@render userId(event.userId, m.audit_detail_actor())}
						{:else}
							<span class="text-sm">{m.audit_detail_anonymous()}</span>
						{/if}
					</div>
				{/if}

				{#if event.targetEntityType}
					<div class={row}>
						<span class="shrink-0 text-sm text-muted-foreground">
							{m.audit_detail_targetType()}
						</span>
						<span class="text-sm">{getAuditTargetTypeLabel(event.targetEntityType)}</span>
					</div>
				{/if}

				{#if event.targetEntityId}
					<div class={row}>
						<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_targetId()}</span>
						{#if event.targetEntityType === 'User'}
							{@render userId(event.targetEntityId, m.audit_detail_targetId())}
						{:else}
							<EntityId value={event.targetEntityId} label={m.audit_detail_targetId()} />
						{/if}
					</div>
				{/if}

				{#if event.metadata}
					<div>
						<span class="text-sm text-muted-foreground">{m.audit_detail_metadata()}</span>
						<pre class="mt-1 rounded-md bg-muted p-2 text-xs whitespace-pre-wrap">{formatMetadata(
								event.metadata
							)}</pre>
					</div>
				{:else}
					<p class="text-sm text-muted-foreground">
						{m.audit_detail_metadata()}: {m.audit_detail_missing()}
					</p>
				{/if}

				<div class={[row, 'border-t pt-4']}>
					<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_eventId()}</span>
					<EntityId value={event.id} label={m.audit_detail_eventId()} />
				</div>
			</div>
		{/if}
	</Dialog.Content>
</Dialog.Root>
