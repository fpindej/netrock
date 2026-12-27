<script lang="ts">
	import { EntityId } from '#lib/components/common';
	import { AssistantPersonalKeys, AssistantTrigger } from '#lib/components/assistant';
	import { refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import {
		workspacePermissionLabel,
		WorkspaceMembers,
		WorkspaceAuditLog,
		WorkspaceAssistantSettings,
		WorkspaceRoles,
		WorkspaceInvitations
	} from '#lib/components/workspaces';
	import { enhance } from '$app/forms';
	import { toast } from '#lib/components/ui/sonner';
	import { onDestroy } from 'svelte';
	import { PageHeader } from '#lib/components/common';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import * as Card from '#lib/components/ui/card';
	import * as m from '#lib/paraglide/messages';
	import type { PageProps } from './$types';

	let { data, form }: PageProps = $props();
	let workspace = $derived(data.workspace);
	let pending = $state(false);
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: workspace.name })}</title>
</svelte:head>

<div class="workspace-canvas">
	<PageHeader title={workspace.name}>
		{#snippet actions()}<AssistantTrigger />{/snippet}
		{#snippet meta()}
			<p class="text-sm text-muted-foreground">
				{m.workspace_singular()} · {workspace.isOwner ? m.workspace_owner() : m.workspace_member()}
			</p>
		{/snippet}
	</PageHeader>
	{#if workspace.isOwner}
		<nav
			class="grid grid-cols-2 gap-1 border-b pb-2 @min-[25rem]:flex @min-[25rem]:flex-wrap"
			aria-label={m.workspace_singular()}
		>
			{#each ['overview', 'members', 'assistant', 'audit'] as view (view)}
				<Button
					variant={data.view === view ? 'secondary' : 'ghost'}
					aria-current={data.view === view ? 'page' : undefined}
					href={resolve(`t/${workspace.tenantId}${view === 'overview' ? '' : '?view=' + view}`)}
				>
					{view === 'members'
						? m.workspace_members()
						: view === 'assistant'
							? m.admin_assistant_title()
							: view === 'audit'
								? m.workspace_audit_title()
								: m.workspace_overview()}
				</Button>
			{/each}
		</nav>
	{/if}
	{#if data.view === 'audit' && workspace.isOwner}
		<WorkspaceAuditLog {workspace} audit={data.audit} filterMember={data.filterMember} />
	{:else if data.view === 'assistant' && workspace.isOwner}
		{#if data.assistantPolicy}
			{#key workspace.tenantId + workspace.membershipId + data.assistantPolicy.revision}
				<WorkspaceAssistantSettings tenantId={workspace.tenantId} policy={data.assistantPolicy} />
			{/key}
		{:else}
			<div class="space-y-3">
				<p role="alert" class="text-sm">{m.workspace_policy_unavailable()}</p>
				<Button variant="outline" onclick={() => refreshAll()}>{m.error_tryAgain()}</Button>
			</div>
		{/if}
	{:else if data.view === 'members' && workspace.isOwner}
		{#key workspace.tenantId + workspace.membershipId}
			<div
				class="grid min-w-0 items-start gap-5 @min-[60rem]:grid-cols-[minmax(0,1.8fr)_minmax(20rem,1fr)]"
			>
				{#key data.members?.pageNumber}
					<WorkspaceMembers
						{workspace}
						members={data.members}
						inventory={data.roles}
						review={data.transferReview}
					/>
				{/key}
				<WorkspaceInvitations
					{workspace}
					invitations={data.pendingInvitations}
					inventory={data.roles}
				/>
			</div>
		{/key}
	{:else}
		{#if form && 'recheck' in form}<p role="alert" class="text-sm text-destructive">
				{form.message}
			</p>{/if}
		<div class="grid min-w-0 gap-5 {workspace.isOwner ? '@min-[54rem]:grid-cols-2' : 'max-w-3xl'}">
			<Card.Root class="@container min-w-0">
				<Card.Header>
					<Card.Title>{m.workspace_access()}</Card.Title>
					<Card.Description>
						{workspace.isOwner ? m.workspace_access_owner() : m.workspace_access_member()}
					</Card.Description>
				</Card.Header>
				<Card.Content>
					<dl
						class="space-y-3 text-sm @min-[29rem]:[&_dd]:mt-0 @min-[29rem]:[&>div]:grid @min-[29rem]:[&>div]:grid-cols-[minmax(0,1fr)_minmax(0,2fr)] @min-[29rem]:[&>div]:items-center @min-[29rem]:[&>div]:gap-3"
					>
						<div>
							<dt class="text-muted-foreground">{m.workspace_access_grants()}</dt>
							<dd class="mt-1 wrap-anywhere">
								{workspace.permissions.map(workspacePermissionLabel).join(', ') ||
									m.workspace_access_none()}
							</dd>
						</div>
						<div>
							<dt class="text-muted-foreground">{m.workspace_id()}</dt>
							<dd class="mt-1"><EntityId label={m.workspace_id()} value={workspace.tenantId} /></dd>
						</div>
						<div>
							<dt class="text-muted-foreground">{m.workspace_membership_id()}</dt>
							<dd class="mt-1">
								<EntityId label={m.workspace_membership_id()} value={workspace.membershipId} />
							</dd>
						</div>
						<div>
							<dt class="text-muted-foreground">{m.profile_personalInfo_email()}</dt>
							<dd class="mt-1 wrap-anywhere">{data.user.email}</dd>
						</div>
					</dl>
				</Card.Content>
			</Card.Root>
			{#if workspace.isOwner}
				<Card.Root class="min-w-0">
					<Card.Header>
						<Card.Title>{m.workspace_name()}</Card.Title>
						<Card.Description>{m.workspace_description()}</Card.Description>
					</Card.Header>
					<Card.Content>
						{#key workspace.membershipId}
							<form
								method="POST"
								use:enhance={({ cancel, controller, formElement }) => {
									if (pending) return cancel();
									pending = true;
									const membership = workspace.membershipId;
									const abort = () => controller.abort();
									lifetime.signal.addEventListener('abort', abort, { once: true });
									return async ({ result, update }) => {
										lifetime.signal.removeEventListener('abort', abort);
										if (lifetime.signal.aborted) return;
										pending = false;
										if (membership !== workspace.membershipId) return;
										if (result.type === 'failure' && result.status === 403) {
											formElement.reset();
											await update();
											await refreshAll();
											return;
										}
										if (
											result.type === 'redirect' &&
											result.location === '/t/' + workspace.tenantId
										)
											toast.success(m.workspace_saved());
										await update();
									};
								}}
								class="space-y-4"
								autocomplete="off"
							>
								<input type="hidden" name="workspace" value={workspace.tenantId} />
								<input type="hidden" name="membership" value={workspace.membershipId} />
								<Label class="sr-only" for="workspace-name">{m.workspace_name()}</Label>
								<Input
									id="workspace-name"
									name="name"
									value={workspace.name}
									maxlength={128}
									required
								/>
								{#if form?.message && !('recheck' in form)}<p
										role="alert"
										class="text-sm text-destructive"
									>
										{form.message}
									</p>
								{/if}
								<div class="flex justify-end">
									<Button type="submit" disabled={pending}>{m.workspace_save()}</Button>
								</div>
							</form>
						{/key}
					</Card.Content>
				</Card.Root>
			{/if}
		</div>
		{#if data.assistantStatus?.membershipId === workspace.membershipId && data.assistantStatus.personalModels && Object.keys(data.assistantStatus.personalModels).length}
			{#key workspace.tenantId + workspace.membershipId}
				<div class="max-w-3xl">
					<AssistantPersonalKeys
						providers={data.assistantStatus.personalModels}
						workspace={{
							tenantId: workspace.tenantId,
							expectedMembershipId: workspace.membershipId
						}}
					/>
				</div>
			{/key}
		{/if}
		{#if workspace.isOwner || workspace.permissions.includes('roles.view')}
			{#key workspace.tenantId + workspace.membershipId + String(workspace.isOwner)}
				<WorkspaceRoles {workspace} inventory={data.roles} />
			{/key}
		{/if}
	{/if}
</div>
