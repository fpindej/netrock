<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { Pagination } from '#lib/components/admin';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import { formatAuditDateFull } from '#lib/utils';
	import type { WorkspaceAccess, WorkspaceAudit } from '#lib/types';
	import * as m from '#lib/paraglide/messages';
	interface Props {
		workspace: WorkspaceAccess;
		audit: WorkspaceAudit | null;
		filterMember: string | null;
	}
	let { workspace, audit, filterMember }: Props = $props();
	const names = new Map<string, () => string>([
		['workspace.renamed', m.workspace_audit_workspace_renamed],
		['workspace.owner_accepted', m.workspace_audit_workspace_owner_accepted],
		['workspace.owner_replaced', m.workspace_audit_workspace_owner_replaced],
		['workspace.owner_transfer_offered', m.workspace_audit_workspace_owner_transfer_offered],
		['workspace.owner_transfer_withdrawn', m.workspace_audit_workspace_owner_transfer_withdrawn],
		['workspace.owner_transfer_accepted', m.workspace_audit_workspace_owner_transfer_accepted],
		['workspace.owner_transfer_demoted', m.workspace_audit_workspace_owner_transfer_demoted],
		['workspace_invitation.issued', m.workspace_audit_workspace_invitation_issued],
		['workspace_invitation.accepted', m.workspace_audit_workspace_invitation_accepted],
		['workspace_invitation.expired', m.workspace_audit_workspace_invitation_expired],
		['workspace_invitation.revoked', m.workspace_audit_workspace_invitation_revoked],
		['workspace_invitation.invalidated', m.workspace_audit_workspace_invitation_invalidated],
		['workspace_membership.enrolled', m.workspace_audit_workspace_membership_enrolled],
		['workspace_member.removed', m.workspace_audit_workspace_member_removed],
		['workspace_member.resumed', m.workspace_audit_workspace_member_resumed],
		['workspace_member.suspended', m.workspace_audit_workspace_member_suspended],
		['workspace_member.roles_changed', m.workspace_audit_workspace_member_roles_changed],
		['workspace_role.created', m.workspace_audit_workspace_role_created],
		['workspace_role.deleted', m.workspace_audit_workspace_role_deleted],
		['workspace_role.permissions_changed', m.workspace_audit_workspace_role_permissions_changed],
		['workspace_role.repositioned', m.workspace_audit_workspace_role_repositioned],
		['workspace_role.renamed', m.workspace_audit_workspace_role_renamed],
		['assistant_key.test_reserved', m.workspace_audit_assistant_key_test_reserved],
		['assistant_key.added', m.workspace_audit_assistant_key_added],
		['assistant_key.replaced', m.workspace_audit_assistant_key_replaced],
		['assistant_key.revoked', m.workspace_audit_assistant_key_revoked],
		['assistant_policy.changed', m.workspace_audit_assistant_policy_changed],
		['assistant.usage.first', m.workspace_audit_assistant_usage_first],
		['assistant.usage.half', m.workspace_audit_assistant_usage_half],
		['assistant.usage.exhausted', m.workspace_audit_assistant_usage_exhausted]
	]);
	const targetLabels = new Map<string, () => string>([
		['Membership', m.workspace_audit_target_id],
		['Role', m.entity_id_role],
		['Invitation', m.workspace_audit_invitation_id],
		['OwnershipTransfer', m.workspace_audit_transfer_id]
	]);
	function link(member: string | null, page = 1) {
		return resolve(
			`t/${workspace.tenantId}?view=audit${member ? '&member=' + member : ''}${page === 1 ? '' : '&page=' + page}`
		);
	}
</script>

{#snippet actor(id: string)}
	{@const name =
		id === workspace.membershipId
			? m.workspace_audit_you()
			: m.workspace_audit_actor({ member: id.slice(-8) })}
	<a
		href={link(id)}
		class="inline-flex min-h-8 items-center text-primary underline-offset-4 hover:underline"
		title={id}
		aria-label={m.workspace_audit_member({ member: name })}
	>
		{name}
	</a>
{/snippet}
<Card.Root class="min-w-0">
	<Card.Header>
		<Card.Title>{m.workspace_audit_title()}</Card.Title>
		<Card.Description>{m.workspace_audit_scope()}</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-3">
		{#if filterMember}
			<div
				class="flex flex-wrap items-center justify-between gap-2 rounded-lg bg-muted px-3 py-2 text-sm"
			>
				<span class="wrap-anywhere">{m.workspace_audit_filter({ member: filterMember })}</span>
				<Button variant="outline" href={link(null)}>{m.workspace_audit_all()}</Button>
			</div>
		{/if}
		{#if !audit}
			<p role="alert" class="text-sm">{m.workspace_audit_unavailable()}</p>
			<Button variant="outline" onclick={() => refreshAll()}>{m.error_tryAgain()}</Button>
		{:else if !audit.items.length}
			<p class="text-sm text-muted-foreground">{m.workspace_audit_empty()}</p>
			{#if audit.pageNumber > 1}<Button variant="outline" href={link(null)}>
					{m.workspace_audit_all()}
				</Button>{/if}
		{:else}
			<ol class="divide-y text-sm">
				{#each audit.items as row (row)}
					{@const action = names.get(row.action)?.() ?? row.action}
					<li class="flex flex-wrap justify-between gap-x-6 gap-y-1 py-3 first:pt-0 last:pb-0">
						<div class="min-w-0">
							<p class="font-medium wrap-anywhere">{action}</p>
							<div class="flex flex-wrap items-center gap-x-2 text-xs text-muted-foreground">
								{@render actor(row.actorMembershipId)}
								{#if row.targetId && row.targetId !== row.actorMembershipId}
									<span aria-hidden="true">→</span>
									{#if row.targetType === 'Membership'}
										{@render actor(row.targetId)}
									{:else}
										{@const id = row.targetId.slice(-8)}
										<span title={row.targetId}>
											{row.targetType === 'Role'
												? m.workspace_audit_role({ id })
												: row.targetType === 'Invitation'
													? m.workspace_audit_invitation({ id })
													: row.targetType === 'OwnershipTransfer'
														? m.workspace_audit_transfer({ id })
														: m.audit_detail_targetId() + ' ' + id}
										</span>
									{/if}
								{/if}
								<details class="min-w-0 text-xs text-muted-foreground open:basis-full">
									<summary
										class="w-fit cursor-pointer rounded-sm py-1.5 hover:text-foreground pointer-coarse:py-3.5"
									>
										{m.workspace_audit_ids()} <span class="sr-only">· {action}</span>
									</summary>
									<div class="flex flex-wrap items-center gap-x-2">
										{m.workspace_audit_actor_id()}
										<EntityId label={m.workspace_audit_actor_id()} value={row.actorMembershipId} />
									</div>
									{#if row.targetId && row.targetType && row.targetId !== row.actorMembershipId}
										{@const label =
											targetLabels.get(row.targetType)?.() ?? m.audit_detail_targetId()}
										<div class="flex flex-wrap items-center gap-x-2">
											{label}
											<EntityId {label} value={row.targetId} />
										</div>
									{/if}
								</details>
							</div>
						</div>
						<time datetime={row.occurredAt} class="text-xs text-muted-foreground tabular-nums">
							{formatAuditDateFull(row.occurredAt, 'UTC')}
						</time>
					</li>
				{/each}
			</ol>
			<Pagination
				pageNumber={audit.pageNumber}
				totalPages={Math.ceil(audit.totalCount / audit.pageSize)}
				onPageChange={(n) => void goto(link(filterMember, n))}
			/>
		{/if}
	</Card.Content>
</Card.Root>
