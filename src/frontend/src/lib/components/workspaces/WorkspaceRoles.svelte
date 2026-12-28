<script lang="ts">
	import { EntityId, PermissionGroupGrid } from '#lib/components/common';
	import { workspacePermissionLabel } from './permission-label';
	import { onDestroy } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { Permissions } from '#lib/utils';
	import { Plus } from '@lucide/svelte';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import * as Card from '#lib/components/ui/card';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import WorkspaceRoleLadder from './WorkspaceRoleLadder.svelte';
	import WorkspacePermissions from './WorkspacePermissions.svelte';
	import { groupWorkspacePermissions } from './permission-groups';
	import { toast } from '#lib/components/ui/sonner';
	import type { WorkspaceAccess, WorkspaceRole, WorkspaceRoles } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	type Edit =
		{ kind: 'create' } | { kind: 'rename' | 'permissions' | 'delete'; role: WorkspaceRole };
	let { workspace, inventory }: { workspace: WorkspaceAccess; inventory: WorkspaceRoles | null } =
		$props();
	let edit = $state<Edit | null>(null);
	let revision = $state('');
	let name = $state('');
	let selected = $state<string[]>([]);
	let pending = $state(false);
	let trigger: HTMLElement | null = null;
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();

	function begin(event: MouseEvent, next: Edit) {
		revision = inventory?.revision ?? '';
		trigger = event.currentTarget as HTMLElement;
		name = next.kind === 'create' ? '' : next.role.name;
		selected = next.kind === 'create' ? [] : [...next.role.permissions];
		edit = next;
	}

	function submit(change: Edit) {
		const tenantId = workspace.tenantId;
		const expectedMembershipId = workspace.membershipId;
		const signal = lifetime.signal;
		if (change.kind === 'create')
			return browserClient.POST('/api/v1/t/{tenantId}/roles', {
				params: { path: { tenantId } },
				body: { expectedMembershipId, name: name.trim(), permissions: selected },
				signal
			});
		const params = { path: { tenantId, roleId: change.role.id } };
		const body = {
			expectedMembershipId,
			expected: {
				name: change.role.name,
				permissions: change.role.permissions,
				rank: change.role.rank,
				revision
			}
		};
		switch (change.kind) {
			case 'rename':
				return browserClient.PUT('/api/v1/t/{tenantId}/roles/{roleId}/name', {
					params,
					body: { ...body, name: name.trim() },
					signal
				});
			case 'permissions':
				return browserClient.PUT('/api/v1/t/{tenantId}/roles/{roleId}/permissions', {
					params,
					body: { ...body, permissions: selected },
					signal
				});
			case 'delete':
				return browserClient.POST('/api/v1/t/{tenantId}/roles/{roleId}/delete', {
					params,
					body,
					signal
				});
		}
	}

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (!edit || pending || cooldown.active) return;
		pending = true;
		const change = edit;
		try {
			const { response, error } = await submit(change);
			if (lifetime.signal.aborted) return;
			if (response.ok) {
				toast.success(
					change.kind === 'create'
						? m.admin_roles_createSuccess()
						: change.kind === 'delete'
							? m.admin_roles_deleteSuccess()
							: m.admin_roles_updateSuccess()
				);
			} else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				if (
					response.status === 400 ||
					response.status === 429 ||
					getErrorCode(error) === 'roles_role_name_taken' ||
					getErrorCode(error) === 'workspace_change_busy'
				)
					return;
			}
		} catch {
			if (lifetime.signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			pending = false;
		}
		edit = null;
		await refreshAll();
	}
</script>

<Card.Root id="workspace-roles" class="scroll-mt-4">
	<Card.Header class="flex-row flex-wrap items-center justify-between gap-3 space-y-0">
		<div class="min-w-0 flex-[1_1_18rem] space-y-1.5">
			<Card.Title>{m.workspace_roles()}</Card.Title>
			<Card.Description>{m.workspace_roles_description()}</Card.Description>
		</div>
		{#if inventory && workspace.isOwner}
			<Button onclick={(event) => begin(event, { kind: 'create' })}>
				<Plus aria-hidden="true" />{m.admin_roles_createRole()}
			</Button>
		{/if}
	</Card.Header>
	<Card.Content>
		{#if !inventory}
			<p role="alert" class="text-sm">
				{m.workspace_roles_unavailable()}
				<Button variant="link" onclick={() => refreshAll()}>{m.workspace_reload()}</Button>
			</p>
		{:else if inventory.roles.length}
			{#key workspace.tenantId + workspace.membershipId + inventory.revision + String(workspace.isOwner)}
				<WorkspaceRoleLadder {workspace} {inventory}>
					{#snippet actions(role, move, saving)}
						{#if workspace.isOwner}<div
								role="group"
								aria-label={role.name}
								class="flex flex-wrap gap-1"
							>
								<Button
									size="sm"
									variant="outline"
									onclick={(event) => begin(event, { kind: 'permissions', role })}
								>
									{m.admin_roles_permissionsTitle()}
								</Button>
								<Button
									size="sm"
									variant="outline"
									disabled={saving}
									aria-label={m.admin_roles_moveRoleNamed({ name: role.name })}
									onclick={() => move(role)}
								>
									{m.admin_roles_move()}
								</Button>
								<Button
									size="sm"
									variant="ghost"
									onclick={(event) => begin(event, { kind: 'rename', role })}
								>
									{m.workspace_roles_rename()}
								</Button>
								{#if role.holderCount === 0}
									<Button
										size="sm"
										variant="ghost"
										class="text-destructive"
										onclick={(event) => begin(event, { kind: 'delete', role })}
									>
										{m.common_delete()}
									</Button>
								{:else}
									<Button
										size="sm"
										variant="ghost"
										disabled
										aria-describedby={'assigned-' + role.id}
									>
										{m.common_delete()}
									</Button>
								{/if}
							</div>
							{#if role.holderCount > 0}
								<p id={'assigned-' + role.id} class="text-xs text-muted-foreground">
									{m.admin_roles_hasUsers()}
								</p>
							{/if}
						{:else if role.permissions.length}
							<details class="text-sm">
								<summary
									class="w-fit cursor-pointer rounded-sm py-3 font-medium text-primary focus-visible:ring-2 focus-visible:ring-ring"
								>
									{m.workspace_roles_inspect()}<span class="sr-only"> · {role.name}</span>
								</summary>
								<WorkspacePermissions permissions={role.permissions} />
							</details>
						{/if}
						<EntityId compact label={m.entity_id_role()} value={role.id} context={role.name} />
					{/snippet}
				</WorkspaceRoleLadder>{/key}
		{:else}
			<p class="text-sm text-muted-foreground">
				{workspace.isOwner ? m.workspace_roles_empty() : m.workspace_roles_none()}
			</p>
		{/if}
	</Card.Content>
</Card.Root>

<Dialog.Root
	open={edit !== null}
	onOpenChange={(open) => {
		if (!open && !pending) edit = null;
	}}
>
	<Dialog.Content
		class={edit?.kind === 'permissions' || edit?.kind === 'create' ? 'sm:max-w-2xl' : undefined}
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
		{#if edit && inventory}
			{@const deleting = edit.kind === 'delete'}
			{@const naming = edit.kind === 'create' || edit.kind === 'rename'}
			{@const action =
				edit.kind === 'create'
					? m.admin_roles_createRole()
					: edit.kind === 'rename'
						? m.workspace_roles_rename()
						: deleting
							? m.admin_roles_deleteRole()
							: m.admin_roles_permissionsTitle()}
			<Dialog.Header>
				<Dialog.Title>{action}</Dialog.Title>
				<Dialog.Description class="wrap-anywhere">
					<span>
						{edit.kind === 'create'
							? m.workspace_roles_scope({ workspace: workspace.name })
							: edit.kind === 'delete'
								? m.workspace_roles_remove({ role: edit.role.name, workspace: workspace.name })
								: m.workspace_roles_target({ role: edit.role.name, workspace: workspace.name })}
					</span>
					{#if edit.kind === 'delete'}
						<span class="mt-2 block text-xs">
							{m.entity_id_role()}
							<bdi dir="ltr" class="font-mono wrap-anywhere select-all">{edit.role.id}</bdi>
						</span>
					{/if}
				</Dialog.Description>
			</Dialog.Header>
			<form onsubmit={save} class="min-w-0 space-y-5">
				{#if naming}
					<div>
						<Label for="workspace-role-name">{m.admin_roles_name()}</Label>
						<Input
							id="workspace-role-name"
							maxlength={64}
							required
							bind:value={name}
							disabled={pending}
						/>
					</div>
				{/if}
				{#if edit.kind === 'create' || edit.kind === 'permissions'}
					<fieldset class="min-w-0" disabled={pending}>
						<legend class="mb-1 text-sm font-medium">{m.admin_roles_permissionsTitle()}</legend>
						{#if inventory.grantablePermissions.some((code) => code.startsWith('assistant.') && code !== 'assistant.use')}
							<p class="mb-2 text-sm text-muted-foreground">{m.workspace_roles_assistant_hint()}</p>
						{/if}
						{#if selected.includes(Permissions.WorkspaceMembers.Manage)}
							<p class="mb-2 text-sm">{m.workspace_roles_delegationHint()}</p>
							{#if edit.kind === 'create' || edit.role.rank === 0}
								<p class="mb-2 text-sm font-medium">{m.workspace_roles_baseHint()}</p>
							{/if}
						{/if}
						<PermissionGroupGrid
							groups={groupWorkspacePermissions(inventory.grantablePermissions)}
							{selected}
							disabled={pending}
							grantable={null}
							label={workspacePermissionLabel}
							idPrefix="workspace-perm"
							onchange={(values) => (selected = values)}
						/>
					</fieldset>
				{/if}
				<Dialog.Footer>
					<Button type="button" variant="outline" disabled={pending} onclick={() => (edit = null)}>
						{m.common_cancel()}
					</Button>
					<Button
						type="submit"
						variant={deleting ? 'destructive' : 'default'}
						disabled={pending || cooldown.active || (naming && !name.trim())}
					>
						{cooldown.active
							? m.common_waitSeconds({ seconds: cooldown.remaining })
							: edit.kind === 'permissions'
								? m.admin_roles_savePermissions()
								: action}
					</Button>
				</Dialog.Footer>
			</form>
		{/if}
	</Dialog.Content>
</Dialog.Root>
