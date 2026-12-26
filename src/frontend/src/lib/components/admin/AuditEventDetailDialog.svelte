<script lang="ts">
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
		/** Links the actor and a user target to the user detail page (needs `users.view`). */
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

	function formatMetadata(metadata: string): string {
		try {
			return JSON.stringify(JSON.parse(metadata), null, 2);
		} catch {
			return metadata;
		}
	}
</script>

{#snippet userId(id: string)}
	{#if linkUsers}
		<a
			href={resolve(`admin/users/${id}`)}
			class="inline-flex min-h-11 items-center font-mono text-xs break-all text-primary underline underline-offset-4 hover:decoration-2"
			aria-label={`${m.audit_detail_openUser()}: ${id}`}
		>
			{id}
		</a>
	{:else}
		<span class="font-mono text-xs break-all">{id}</span>
	{/if}
{/snippet}

<Dialog.Root bind:open>
	<Dialog.Content
		class="max-h-[calc(100dvh-2rem)] overflow-y-auto sm:max-w-md"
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
				<div class="flex items-center justify-between gap-4">
					<span class="text-sm text-muted-foreground">{m.audit_detail_action()}</span>
					<Badge variant={getAuditActionVariant(event.action)}>
						{getAuditActionLabel(event.action)}
					</Badge>
				</div>

				<div class="flex items-center justify-between gap-4">
					<span class="text-sm text-muted-foreground">{m.audit_detail_timestamp()}</span>
					<span class="text-sm">{formatAuditDateFull(event.createdAt, 'UTC')}</span>
				</div>

				{#if showActor}
					<div class="flex items-center justify-between gap-4">
						<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_actor()}</span>
						{#if event.userId}
							{@render userId(event.userId)}
						{:else}
							<span class="text-sm">{m.audit_detail_anonymous()}</span>
						{/if}
					</div>
				{/if}

				{#if event.targetEntityType}
					<div class="flex items-center justify-between gap-4">
						<span class="text-sm text-muted-foreground">{m.audit_detail_targetType()}</span>
						<span class="text-sm">{getAuditTargetTypeLabel(event.targetEntityType)}</span>
					</div>
				{/if}

				{#if event.targetEntityId}
					<div class="flex items-center justify-between gap-4">
						<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_targetId()}</span>
						{#if event.targetEntityType === 'User'}
							{@render userId(event.targetEntityId)}
						{:else}
							<span class="font-mono text-xs break-all">{event.targetEntityId}</span>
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

				<div class="flex items-center justify-between gap-4 border-t pt-4">
					<span class="shrink-0 text-sm text-muted-foreground">{m.audit_detail_eventId()}</span>
					<span class="font-mono text-xs break-all">{event.id}</span>
				</div>
			</div>
		{/if}
	</Dialog.Content>
</Dialog.Root>
