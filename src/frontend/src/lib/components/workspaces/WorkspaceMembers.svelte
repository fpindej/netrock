<script lang="ts">
	import { onDestroy } from 'svelte';
	import { goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import * as Card from '#lib/components/ui/card';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Pagination } from '#lib/components/admin';
	import { Button } from '#lib/components/ui/button';
	import { Checkbox } from '#lib/components/ui/checkbox';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import type {
		WorkspaceAccess,
		WorkspaceRoles,
		WorkspaceMember,
		WorkspaceMembers
	} from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		workspace: WorkspaceAccess;
		members: WorkspaceMembers | null;
		inventory: WorkspaceRoles | null;
	}

	let { workspace, members, inventory }: Props = $props();
	type Change = { kind: 'roles' | 'suspension' | 'remove'; member: WorkspaceMember };
	let change = $state<Change | null>(null);
	let selected = $state<string[]>([]);
	let pending = $state(false);
	let trigger: HTMLElement | null = null;
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();
	const roles = $derived(new Map(inventory?.roles.map((role) => [role.id, role.name])));

	function begin(event: MouseEvent, member: WorkspaceMember, kind: Change['kind']) {
		trigger = event.currentTarget as HTMLElement;
		selected = [...member.roleIds];
		change = { member, kind };
	}

	function submit({ kind, member }: Change) {
		const params = { path: { tenantId: workspace.tenantId, membershipId: member.membershipId } };
		const signal = lifetime.signal;
		const body = {
			expectedMembershipId: workspace.membershipId,
			expected: { roleIds: member.roleIds, isSuspended: member.isSuspended }
		};
		switch (kind) {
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

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (!change || pending || cooldown.active) return;
		pending = true;
		try {
			const { response, error } = await submit(change);
			if (lifetime.signal.aborted) return;
			if (response.status === 204)
				toast.success(m.workspace_members_updated({ workspace: workspace.name }));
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

<Card.Root>
	<Card.Header>
		<Card.Title>
			{m.workspace_members()}{members ? ' · ' + members.totalCount : ''}
		</Card.Title>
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
			<ul class="divide-y">
				{#each members.items as member (member.membershipId)}
					{@const name = member.email || member.membershipId}
					<li class="flex flex-wrap items-center justify-between gap-3 py-4 first:pt-0 last:pb-0">
						<div class="min-w-0 space-y-1 text-sm">
							<h3 class="font-semibold wrap-anywhere">{name}</h3>
							<p class="wrap-anywhere text-muted-foreground">
								{#if member.isSuspended}<span class="font-semibold text-foreground">
										{m.workspace_members_suspended()}
									</span> ·
								{/if}
								{member.isOwner
									? m.workspace_owner()
									: member.roleIds.map((id) => roles.get(id)).join(', ') ||
										m.workspace_members_no_roles()}
							</p>
						</div>
						{#if member.canManage && !member.isOwner && member.membershipId !== workspace.membershipId}
							<div role="group" aria-label={name} class="flex w-full flex-wrap gap-1 @sm:w-auto">
								{#if roles.size}
									<Button
										variant="outline"
										class="grow @sm:grow-0"
										size="sm"
										onclick={(e) => begin(e, member, 'roles')}
									>
										{m.workspace_members_roles()}
									</Button>
								{/if}
								<Button
									variant="ghost"
									class="grow @sm:w-32 @sm:grow-0"
									size="sm"
									onclick={(e) => begin(e, member, 'suspension')}
								>
									{member.isSuspended
										? m.workspace_members_resume()
										: m.workspace_members_suspend()}
								</Button>
								<Button
									variant="ghost"
									class="grow text-destructive @sm:grow-0"
									size="sm"
									onclick={(e) => begin(e, member, 'remove')}
								>
									{m.workspace_members_remove()}
								</Button>
							</div>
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
			{@const target = {
				workspace: workspace.name,
				member: change.member.email || change.member.membershipId
			}}
			{@const restoring = change.member.isSuspended}
			{@const editing = change.kind === 'roles'}
			{@const removing = change.kind === 'remove'}
			{@const action = editing
				? m.workspace_members_roles()
				: removing
					? m.workspace_members_remove()
					: restoring
						? m.workspace_members_resume()
						: m.workspace_members_suspend()}
			<Dialog.Header>
				<Dialog.Title>{action}</Dialog.Title>
				<Dialog.Description class="wrap-anywhere">
					{editing
						? m.workspace_members_roles_hint(target)
						: removing
							? m.workspace_members_remove_hint(target)
							: restoring
								? m.workspace_members_resume_hint(target)
								: m.workspace_members_suspend_hint(target)}
				</Dialog.Description>
			</Dialog.Header>
			<form onsubmit={save} class="min-w-0 space-y-4">
				{#if editing}
					<fieldset disabled={pending} class="min-w-0">
						<legend class="sr-only">{m.workspace_roles()}</legend>
						{#each inventory.roles as role (role.id)}
							<Label class="flex min-h-11 cursor-pointer items-center gap-3 font-normal">
								<Checkbox
									checked={selected.includes(role.id)}
									onCheckedChange={(checked) =>
										(selected = checked
											? [...selected, role.id]
											: selected.filter((id) => id !== role.id))}
								/>
								<span class="wrap-anywhere">{role.name}</span>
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
