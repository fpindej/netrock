<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import { onDestroy } from 'svelte';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import { formatAuditDateFull, Permissions } from '#lib/utils';
	import { createCooldown } from '#lib/state';
	import * as Card from '#lib/components/ui/card';
	import { Badge } from '#lib/components/ui/badge';
	import { Ellipsis, Crown } from '@lucide/svelte';
	import * as Menu from '#lib/components/ui/dropdown-menu';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Pagination } from '#lib/components/admin';
	import { Button } from '#lib/components/ui/button';
	import { Checkbox } from '#lib/components/ui/checkbox';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import type {
		WorkspaceAccess,
		WorkspaceTransferReview,
		WorkspaceRoles,
		WorkspaceMember,
		WorkspaceMembers
	} from '#lib/types';
	import * as m from '#lib/paraglide/messages';
	import { memberNames } from './member-names';

	interface Props {
		workspace: WorkspaceAccess;
		members: WorkspaceMembers | null;
		inventory: WorkspaceRoles | null;
		review: WorkspaceTransferReview | null;
	}

	let { workspace, members, inventory, review }: Props = $props();
	type Change =
		| { kind: 'roles' | 'suspension' | 'remove'; member: WorkspaceMember }
		| { kind: 'transfer'; member: WorkspaceMember; previous: WorkspaceTransferReview['transfer'] };
	const offer = $derived(workspace.isOwner ? review?.transfer : null);
	function blocked(reason: WorkspaceMember['lockReason']) {
		switch (reason) {
			case 'Level':
				return m.error_workspaceLevelProtected();
			case 'Grants':
				return m.error_workspaceGrantsProtected();
			case 'Delegation':
				return m.error_workspaceDelegationProtected();
			case 'Self':
				return m.workspace_members_self();
			default:
				return m.workspace_members_reserved();
		}
	}
	const { nameOf, references } = $derived(
		memberNames(members?.items ?? [], m.workspace_member_unavailable())
	);
	let change = $state<Change | null>(null);
	let selected = $state<string[]>([]);
	let pending = $state(false);
	let trigger: HTMLElement | null = null;
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();
	const roles = $derived(new Map(inventory?.roles.map((role) => [role.id, role.name])));

	function begin(member: WorkspaceMember, kind: Change['kind'], button?: HTMLElement) {
		trigger = button ?? document.getElementById('actions-' + member.membershipId);
		selected = [...member.roleIds];
		if (kind === 'transfer') {
			if (!review || (review.transfer && !review.transfer.canReplace)) return;
			change = { member, kind, previous: review.transfer };
		} else change = { member, kind };
	}

	function submit(action: Change) {
		const { kind, member } = action;
		const params = { path: { tenantId: workspace.tenantId, membershipId: member.membershipId } };
		const signal = lifetime.signal;
		const body = {
			expectedMembershipId: workspace.membershipId,
			expected: {
				roleIds: member.roleIds,
				isSuspended: member.isSuspended,
				roleRevision: inventory?.revision
			}
		};
		switch (kind) {
			case 'transfer':
				return browserClient.POST('/api/v1/t/{tenantId}/ownership-transfers', {
					params: { path: { tenantId: workspace.tenantId } },
					signal,
					body: {
						expectedMembershipId: workspace.membershipId,
						recipientMembershipId: member.membershipId,
						expectedOfferId: action.previous?.id ?? null
					}
				});
			case 'roles':
				return browserClient.PUT('/api/v1/t/{tenantId}/members/{membershipId}/roles', {
					params,
					signal,
					body: { ...body, roleIds: selected }
				});
			case 'suspension':
				return browserClient.PUT('/api/v1/t/{tenantId}/members/{membershipId}/suspension', {
					params,
					signal,
					body: { ...body, suspended: !member.isSuspended }
				});
			case 'remove':
				return browserClient.POST('/api/v1/t/{tenantId}/members/{membershipId}/remove', {
					params,
					signal,
					body
				});
		}
	}

	async function save(action: Change | { kind: 'withdraw'; offerId: string }) {
		if (pending || cooldown.active) return;
		pending = true;
		try {
			const { response, error } =
				action.kind === 'withdraw'
					? await browserClient.POST(
							'/api/v1/t/{tenantId}/ownership-transfers/{offerId}/withdraw',
							{
								params: { path: { tenantId: workspace.tenantId, offerId: action.offerId } },
								body: { expectedMembershipId: workspace.membershipId },
								signal: lifetime.signal
							}
						)
					: await submit(action);
			if (lifetime.signal.aborted) return;
			if (response.status === (action.kind === 'transfer' ? 201 : 204))
				toast.success(
					action.kind === 'withdraw'
						? m.workspace_transfer_withdrawn()
						: action.kind === 'transfer'
							? m.workspace_transfer_sent({ workspace: workspace.name })
							: m.workspace_members_updated({ workspace: workspace.name })
				);
			else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				if (response.status === 429 || getErrorCode(error) === 'workspace_change_busy') return;
			}
		} catch {
			if (lifetime.signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			pending = false;
		}
		change = null;
		await refreshAll();
	}
</script>

<Card.Root class="min-w-0">
	<Card.Header>
		<div class="flex flex-wrap items-center justify-between gap-x-4">
			<Card.Title>{m.workspace_members()}{members ? ' · ' + members.totalCount : ''}</Card.Title>
			<div class="flex flex-wrap gap-x-4">
				{#if workspace.isOwner}
					<a
						class="inline-flex min-h-11 items-center text-sm font-medium text-primary hover:underline @min-[60rem]:hidden"
						href="#invitations"
					>
						{m.workspace_invites_create()}
					</a>{/if}
				<a
					class="inline-flex min-h-11 items-center text-sm font-medium text-primary hover:underline"
					href={resolve(`t/${workspace.tenantId}#workspace-roles`)}
				>
					{m.workspace_roles()}
				</a>
			</div>
		</div>
		<Card.Description class="wrap-anywhere">
			{m.workspace_members_scope({ workspace: workspace.name })}
		</Card.Description>
	</Card.Header>
	<Card.Content class="@container space-y-5">
		{#if !members || !inventory || members.items.some( (item) => item.roleIds.some((id) => !roles.has(id)) )}
			<p role="alert" class="text-sm">
				{m.workspace_members_unavailable()}
				<Button variant="link" onclick={() => refreshAll()}>{m.workspace_reload()}</Button>
			</p>
		{:else}
			{#if workspace.isOwner && !review}
				<p role="alert" class="text-sm">
					{m.workspace_transfer_unavailable()}
					<Button variant="link" onclick={() => refreshAll()}>{m.workspace_reload()}</Button>
				</p>
			{:else if offer}
				{@const current = offer}
				<div
					class="flex flex-wrap items-center justify-between gap-3 rounded-lg bg-muted p-3 text-sm"
				>
					<div class="min-w-0 space-y-1 wrap-anywhere">
						<p class="font-medium">
							{m.workspace_transfer_pending({ member: nameOf(current.recipientMembershipId) })}
						</p>
						<p class="text-muted-foreground">
							{m.workspace_offer_expires({ date: formatAuditDateFull(current.expiresAt, 'UTC') })}
						</p>
					</div>
					{#if current.canWithdraw}
						<Button
							variant="outline"
							size="sm"
							disabled={pending || cooldown.active}
							onclick={() => save({ kind: 'withdraw', offerId: current.id })}
						>
							{cooldown.active
								? m.common_waitSeconds({ seconds: cooldown.remaining })
								: m.workspace_transfer_withdraw()}
						</Button>
					{/if}
				</div>
			{/if}
			<ul class="divide-y">
				{#each members.items as member (member.membershipId)}
					{@const name = nameOf(member.membershipId)}
					{@const address = member.email || m.workspace_member_unavailable()}
					<li class="flex flex-wrap items-center justify-between gap-3 py-4 first:pt-0 last:pb-0">
						<div class="min-w-0 space-y-1 text-sm">
							<h3 class="font-semibold wrap-anywhere"><bdi>{address}</bdi></h3>
							<div class="flex flex-wrap items-center gap-1.5 py-1">
								{#if member.isSuspended}<Badge variant="outline">
										{m.workspace_members_suspended()}
									</Badge>{/if}
								{#if member.isOwner}
									<Badge variant="secondary" class="gap-1">
										<Crown class="size-3.5" aria-hidden="true" />{m.workspace_owner()}
									</Badge>
								{:else}
									{#each member.roleIds as id (id)}
										<Badge variant="secondary" class="max-w-full">
											<bdi class="min-w-0 wrap-anywhere">{roles.get(id)}</bdi>
										</Badge>
									{:else}
										<span class="text-sm text-muted-foreground">
											{m.workspace_members_no_roles()}
										</span>
									{/each}
								{/if}
							</div>
							<EntityId
								compact
								label={m.entity_id_membership()}
								value={member.membershipId}
								context={address}
								reference={references.get(member.membershipId)}
							/>
							{#if workspace.isOwner}
								<a
									class="inline-flex min-h-8 items-center text-primary underline-offset-4 hover:underline"
									href={resolve(`t/${workspace.tenantId}?view=audit&member=${member.membershipId}`)}
									aria-label={m.workspace_audit_member({ member: name })}
								>
									{m.workspace_audit_title()}
								</a>
							{/if}
						</div>
						{#if member.canManage && !member.isOwner && member.membershipId !== workspace.membershipId}
							<div role="group" aria-label={name} class="flex w-full flex-wrap gap-1 @sm:w-auto">
								{#if roles.size}
									<Button
										variant="outline"
										class="grow @sm:grow-0"
										size="sm"
										onclick={(e) => begin(member, 'roles', e.currentTarget)}
									>
										{m.workspace_members_roles()}
									</Button>
								{/if}
								<Menu.Root>
									<Menu.Trigger id={'actions-' + member.membershipId}>
										{#snippet child({ props })}
											<Button
												{...props}
												variant="ghost"
												size="icon-sm"
												aria-label={m.workspace_members_actions({ member: name })}
											>
												<Ellipsis aria-hidden="true" />
											</Button>
										{/snippet}
									</Menu.Trigger>
									<Menu.Content
										align="end"
										class="min-w-44"
										onCloseAutoFocus={(event) => {
											if (change) event.preventDefault();
										}}
									>
										<Menu.Item onSelect={() => begin(member, 'suspension')}>
											{member.isSuspended
												? m.workspace_members_resume()
												: m.workspace_members_suspend()}
										</Menu.Item>
										{#if workspace.isOwner && review && (!offer || offer.canReplace) && member.email && !member.isSuspended}
											<Menu.Item onSelect={() => begin(member, 'transfer')}>
												{offer ? m.workspace_transfer_replace() : m.workspace_transfer_action()}
											</Menu.Item>
										{/if}
										{#if workspace.isOwner}<Menu.Separator />
											<Menu.Item variant="destructive" onSelect={() => begin(member, 'remove')}>
												{m.workspace_members_remove()}
											</Menu.Item>{/if}
									</Menu.Content>
								</Menu.Root>
							</div>
						{:else if member.lockReason && !workspace.isOwner}
							<p class="max-w-sm text-sm text-muted-foreground">{blocked(member.lockReason)}</p>
						{/if}
					</li>
				{/each}
			</ul>
			<Pagination
				pageNumber={members.pageNumber}
				totalPages={Math.ceil(members.totalCount / members.pageSize)}
				onPageChange={(n) => void goto(resolve(`t/${workspace.tenantId}?view=members&page=${n}`))}
			/>
		{/if}
	</Card.Content>
</Card.Root>

<Dialog.Root
	open={change !== null}
	onOpenChange={(open) => {
		if (!open && !pending) change = null;
	}}
>
	<Dialog.Content
		showCloseButton={!pending}
		escapeKeydownBehavior={pending ? 'ignore' : 'close'}
		interactOutsideBehavior={pending ? 'ignore' : 'close'}
		onCloseAutoFocus={(event) => {
			if (trigger?.isConnected) {
				event.preventDefault();
				trigger.focus();
			}
		}}
	>
		{#if change && inventory}
			{@const restoring = change.member.isSuspended}
			{@const editing = change.kind === 'roles'}
			{@const removing = change.kind === 'remove'}
			{@const exact = !editing}
			{@const target = {
				workspace: workspace.name,
				member: exact
					? change.member.email || m.workspace_member_unavailable()
					: nameOf(change.member.membershipId)
			}}
			{@const action =
				change.kind === 'transfer'
					? change.previous
						? m.workspace_transfer_replace()
						: m.workspace_transfer_action()
					: editing
						? m.workspace_members_roles()
						: removing
							? m.workspace_members_remove()
							: restoring
								? m.workspace_members_resume()
								: m.workspace_members_suspend()}
			<Dialog.Header>
				<Dialog.Title>{action}</Dialog.Title>
				<Dialog.Description class="wrap-anywhere">
					<span>
						{change.kind === 'transfer'
							? m.workspace_transfer_warning(target)
							: editing
								? m.workspace_members_roles_hint(target)
								: removing
									? m.workspace_members_remove_hint(target)
									: restoring
										? m.workspace_members_resume_hint(target)
										: m.workspace_members_suspend_hint(target)}
					</span>
					{#if change.kind === 'transfer' && change.previous}
						{@const previousId = change.previous.recipientMembershipId}
						{@const previousEmail = members?.items.find(
							(member) => member.membershipId === previousId
						)?.email}
						<span class="mt-2 block">
							{m.workspace_transfer_replaces({
								member: previousEmail ? previousEmail + ' · ' + previousId : previousId
							})}
						</span>
					{/if}

					{#if exact}
						<span class="mt-2 block text-xs">
							{m.entity_id_membership()}
							<bdi dir="ltr" class="font-mono wrap-anywhere select-all">
								{change.member.membershipId}
							</bdi>
						</span>
						<span class="block text-xs">
							{m.workspace_id()}
							<bdi dir="ltr" class="font-mono wrap-anywhere select-all">{workspace.tenantId}</bdi>
						</span>
					{/if}
				</Dialog.Description>
			</Dialog.Header>
			<form
				onsubmit={(e) => {
					e.preventDefault();
					if (change) void save(change);
				}}
				class="min-w-0 space-y-4"
			>
				{#if editing}
					{#if workspace.isOwner && inventory.roles.some((role) => selected.includes(role.id) && role.permissions.includes(Permissions.WorkspaceMembers.Manage))}
						<p class="text-sm text-muted-foreground">{m.workspace_members_delegationRecovery()}</p>
					{/if}
					{#if !change.member.canGrantRoles}
						<p class="text-sm text-muted-foreground">{m.workspace_members_unverified()}</p>
					{/if}
					<fieldset disabled={pending} class="min-w-0">
						<legend class="sr-only">{m.workspace_roles()}</legend>
						{#each inventory.roles as role (role.id)}
							<Label class="flex min-h-11 cursor-pointer items-center gap-3 font-normal">
								<Checkbox
									disabled={role.assignmentLock !== null ||
										(!change.member.canGrantRoles && !change.member.roleIds.includes(role.id))}
									checked={selected.includes(role.id)}
									onCheckedChange={(checked) =>
										(selected = checked
											? [...selected, role.id]
											: selected.filter((id) => id !== role.id))}
								/>
								<span class="wrap-anywhere">
									{role.name}
									{#if role.assignmentLock}<span class="block text-xs text-muted-foreground">
											{blocked(role.assignmentLock)}
										</span>{/if}
								</span>
							</Label>
						{/each}
					</fieldset>
				{/if}
				<Dialog.Footer>
					<Button
						type="button"
						variant="outline"
						disabled={pending}
						onclick={() => (change = null)}
					>
						{m.common_cancel()}
					</Button>
					<Button
						type="submit"
						variant={removing ? 'destructive' : 'default'}
						disabled={pending ||
							cooldown.active ||
							(editing &&
								selected.length === change.member.roleIds.length &&
								change.member.roleIds.every((id) => selected.includes(id)))}
					>
						{cooldown.active
							? m.common_waitSeconds({ seconds: cooldown.remaining })
							: editing
								? m.workspace_members_save()
								: action}
					</Button>
				</Dialog.Footer>
			</form>
		{/if}
	</Dialog.Content>
</Dialog.Root>
