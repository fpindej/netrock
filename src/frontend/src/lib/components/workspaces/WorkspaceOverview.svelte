<script lang="ts">
	import { resolve } from '$app/paths';
	import { ArrowRight, ShieldCheck, Users, Sparkles, KeyRound } from '@lucide/svelte';
	import { useAssistant } from '#lib/components/assistant';
	import { EntityId } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import * as Card from '#lib/components/ui/card';
	import type { WorkspaceAccess } from '#lib/types';
	import * as m from '#lib/paraglide/messages';
	import WorkspacePermissions from './WorkspacePermissions.svelte';

	interface Props {
		workspace: WorkspaceAccess;
	}
	let { workspace }: Props = $props();
	const assistant = useAssistant();
	const roles = $derived(workspace.permissions.includes('roles.view'));
	const Icon = $derived(
		workspace.canManageMembers
			? Users
			: roles
				? ShieldCheck
				: assistant?.available
					? Sparkles
					: KeyRound
	);
</script>

<Card.Root class="@container min-w-0">
	<div class="flex flex-col items-start gap-4 p-5 @sm:flex-row @sm:p-6">
		<div
			class="flex size-11 shrink-0 items-center justify-center rounded-xl bg-primary/10 text-primary"
		>
			<Icon aria-hidden="true" class="size-6" />
		</div>
		<div class="min-w-0 space-y-2">
			{#if workspace.canManageMembers}
				<h2 class="text-lg font-semibold">{m.workspace_team()}</h2>
				<p class="text-sm text-muted-foreground">
					{workspace.isOwner ? m.workspace_team_hint() : m.workspace_delegate_hint()}
				</p>
				<div class="flex flex-wrap gap-2 pt-2">
					<Button
						class="h-auto min-h-11 whitespace-normal"
						href={resolve(`t/${workspace.tenantId}?view=members`)}
					>
						{m.workspace_manage_members()}<ArrowRight aria-hidden="true" />
					</Button>
					<Button
						class="h-auto min-h-11 whitespace-normal"
						variant="outline"
						href="#workspace-roles"
					>
						{workspace.isOwner ? m.workspace_manage_roles() : m.workspace_read_roles()}
					</Button>
				</div>
			{:else if roles}
				<h2 class="text-lg font-semibold">{m.workspace_roles()}</h2>
				<p class="text-sm text-muted-foreground">{m.workspace_read_roles_hint()}</p>
				<Button class="h-auto min-h-11 whitespace-normal" href="#workspace-roles">
					{m.workspace_read_roles()}<ArrowRight aria-hidden="true" />
				</Button>
			{:else if assistant?.available}
				<h2 class="text-lg font-semibold">{m.nav_assistant()}</h2>
				<Button
					class="h-auto min-h-11 whitespace-normal"
					href={resolve(`t/${workspace.tenantId}/assistant`)}
				>
					{m.workspace_open_chat()}<ArrowRight aria-hidden="true" />
				</Button>
			{:else}
				<h2 class="text-lg font-semibold">{m.workspace_access()}</h2>
				<p class="text-sm text-muted-foreground">
					{workspace.permissions.length ? m.workspace_review_hint() : m.workspace_no_role()}
				</p>
			{/if}
		</div>
	</div>
	<div class="mx-5 divide-y border-t @sm:mx-6">
		<details class="text-sm">
			<summary
				class="w-fit cursor-pointer rounded-sm py-3 font-medium focus-visible:ring-2 focus-visible:ring-ring"
			>
				{m.workspace_view_access()}
			</summary>
			<div class="space-y-4 pb-4">
				<p class="text-muted-foreground">
					{workspace.isOwner
						? m.workspace_access_owner()
						: workspace.canManageMembers
							? m.workspace_delegate_hint()
							: m.workspace_access_member()}
				</p>
				{#if workspace.permissions.length}
					<WorkspacePermissions permissions={workspace.permissions} />
				{/if}
			</div>
		</details>
		<details class="text-sm">
			<summary
				class="w-fit cursor-pointer rounded-sm py-3 text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring"
			>
				{m.workspace_technical_details()}
			</summary>
			<dl class="space-y-3 pb-4">
				<div>
					<dt class="text-muted-foreground">{m.workspace_id()}</dt>
					<dd class="mt-1">
						<EntityId label={m.workspace_id()} value={workspace.tenantId} />
					</dd>
				</div>
				<div>
					<dt class="text-muted-foreground">{m.workspace_membership_id()}</dt>
					<dd class="mt-1">
						<EntityId label={m.workspace_membership_id()} value={workspace.membershipId} />
					</dd>
				</div>
			</dl>
		</details>
	</div>
</Card.Root>
