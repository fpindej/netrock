<script lang="ts">
	import { AssistantPersonalKeys, AssistantTrigger } from '#lib/components/assistant';
	import { refreshAll } from '$app/navigation';
	import {
		WorkspaceOverview,
		WorkspaceMembers,
		WorkspaceAuditLog,
		WorkspaceAssistantSettings,
		WorkspaceAssistantKeys,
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
		{#key workspace.tenantId + workspace.membershipId}
			<WorkspaceAssistantKeys
				tenantId={workspace.tenantId}
				membershipId={workspace.membershipId}
				status={data.assistantStatus}
			/>
		{/key}
	{:else if data.view === 'members' && workspace.canManageMembers}
		{#key workspace.tenantId + workspace.membershipId + String(workspace.isOwner) + data.roles?.revision}
			<div
				class="grid min-w-0 items-start gap-5 {workspace.isOwner
					? '@min-[60rem]:grid-cols-[minmax(0,1.8fr)_minmax(20rem,1fr)]'
					: 'max-w-4xl'}"
			>
				{#key data.members?.pageNumber}
					<WorkspaceMembers
						{workspace}
						members={data.members}
						inventory={data.roles}
						review={data.transferReview}
					/>
				{/key}
				{#if workspace.isOwner}<WorkspaceInvitations
						{workspace}
						invitations={data.pendingInvitations}
						inventory={data.roles}
					/>{/if}
			</div>
		{/key}
	{:else}
		{#if form && 'recheck' in form}<p role="alert" class="text-sm text-destructive">
				{form.message}
			</p>{/if}
		<div
			class="grid min-w-0 gap-5 {workspace.isOwner
				? 'items-start @min-[54rem]:grid-cols-[minmax(0,1.5fr)_minmax(20rem,1fr)]'
				: 'max-w-3xl'}"
		>
			{#key workspace.membershipId}
				<WorkspaceOverview {workspace} />
			{/key}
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
			{#key workspace.tenantId + workspace.membershipId + String(workspace.isOwner) + data.roles?.revision}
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
		{#if workspace.canManageMembers || workspace.permissions.includes('roles.view')}
			{#key workspace.tenantId + workspace.membershipId + String(workspace.isOwner)}
				<WorkspaceRoles {workspace} inventory={data.roles} />
			{/key}
		{/if}
	{/if}
</div>
