<script lang="ts">
	import { Badge } from '#lib/components/ui/badge';
	import { MailPlus } from '@lucide/svelte';
	import { onDestroy } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, getErrorCode, handleMutationError } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import { formatAuditDateFull } from '#lib/utils';
	import * as Card from '#lib/components/ui/card';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import * as Select from '#lib/components/ui/select';
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import { Input } from '#lib/components/ui/input';
	import { toast } from '#lib/components/ui/sonner';
	import type { WorkspaceAccess, PendingWorkspaceInvitation, WorkspaceRoles } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		workspace: WorkspaceAccess;
		invitations: PendingWorkspaceInvitation[] | null;
		inventory: WorkspaceRoles | null;
	}
	let { workspace, invitations, inventory }: Props = $props();
	let email = $state('');
	let selection = $state('none');
	const role = $derived(inventory?.roles.find((item) => item.id === selection));
	let revoking = $state<PendingWorkspaceInvitation | null>(null);
	let pending = $state(false);
	const cooldown = createCooldown();
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());

	async function save(event: Event, invitation?: PendingWorkspaceInvitation) {
		event.preventDefault();
		if (
			pending ||
			cooldown.active ||
			!invitations ||
			(!invitation && (!inventory || !email.trim() || (selection !== 'none' && !role)))
		)
			return;
		const signal = lifetime.signal;
		const tenantId = workspace.tenantId;
		const expectedMembershipId = workspace.membershipId;
		pending = true;
		try {
			const { response, error } = invitation
				? await browserClient.POST('/api/v1/t/{tenantId}/invitations/{invitationId}/revoke', {
						params: { path: { tenantId, invitationId: invitation.id } },
						signal,
						body: { expectedMembershipId }
					})
				: await browserClient.POST('/api/v1/t/{tenantId}/invitations', {
						params: { path: { tenantId } },
						signal,
						body: {
							expectedMembershipId,
							email: email.trim(),
							roleId: role?.id ?? null,
							roleRevision: role ? inventory?.revision : undefined
						}
					});
			if (signal.aborted) return;
			if (response.status === (invitation ? 204 : 201)) {
				if (!invitation) {
					email = '';
					selection = 'none';
				}
				toast.success(
					invitation
						? m.workspace_invites_revoked()
						: m.workspace_invites_created({ workspace: workspace.name })
				);
			} else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				if (
					response.status === 429 ||
					getErrorCode(error) === 'workspace_change_busy' ||
					(!invitation && response.status === 400)
				)
					return;
			}
		} catch {
			if (signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			pending = false;
		}
		revoking = null;
		await refreshAll();
	}
</script>

<Card.Root id="invitations" class="min-w-0 scroll-mt-4">
	<Card.Header>
		<Card.Title class="flex items-start gap-2 wrap-anywhere">
			<MailPlus class="size-5 shrink-0 text-primary" aria-hidden="true" />
			{m.workspace_invites({ workspace: workspace.name })}
		</Card.Title>
		<Card.Description>{m.workspace_invites_help()}</Card.Description>
	</Card.Header>
	<Card.Content class="space-y-5">
		{#if !invitations || !inventory}
			<p role="alert" class="text-sm">
				{m.workspace_invites_unavailable()}
				<Button variant="link" onclick={() => refreshAll()}>{m.workspace_reload()}</Button>
			</p>
		{:else}
			<form class="space-y-4" onsubmit={(e) => save(e)}>
				<div class="space-y-2">
					<Label for="invitation-email">{m.profile_personalInfo_email()}</Label>
					<Input
						id="invitation-email"
						type="email"
						required
						maxlength={256}
						autocomplete="off"
						disabled={pending}
						bind:value={email}
					/>
				</div>
				{#if inventory.roles.length || selection !== 'none'}
					<div class="space-y-2">
						<Label for="invitation-role">{m.workspace_invites_role()}</Label>
						<Select.Root type="single" bind:value={selection} disabled={pending}>
							<Select.Trigger id="invitation-role" class="w-full min-w-0">
								<span class="truncate">{role?.name ?? m.workspace_members_no_roles()}</span>
							</Select.Trigger>
							<Select.Content>
								<Select.Item value="none" label={m.workspace_members_no_roles()} />
								{#each inventory.roles as item (item.id)}
									<Select.Item value={item.id} label={item.name} class="wrap-anywhere" />
								{/each}
							</Select.Content>
						</Select.Root>
					</div>
				{/if}
				<div class="flex justify-end">
					<Button
						type="submit"
						disabled={pending ||
							cooldown.active ||
							!email.trim() ||
							(selection !== 'none' && !role)}
					>
						{cooldown.active
							? m.common_waitSeconds({ seconds: cooldown.remaining })
							: m.workspace_invites_create()}
					</Button>
				</div>
			</form>
			<div class="space-y-2 border-t pt-4 text-sm">
				<h3 class="flex items-center gap-2 font-semibold">
					{m.workspace_invites_pending()}<Badge variant="secondary">{invitations.length}</Badge>
				</h3>
				{#if invitations.length}
					<ul class="divide-y">
						{#each invitations as invitation (invitation.id)}
							<li class="flex flex-wrap items-center justify-between gap-2 py-3 last:pb-0">
								<div class="min-w-0 space-y-1 wrap-anywhere">
									<p class="font-medium"><bdi>{invitation.email}</bdi></p>
									<p><bdi>{invitation.roleName ?? m.workspace_members_no_roles()}</bdi></p>
									<p class="text-muted-foreground">
										{m.workspace_offer_expires({
											date: formatAuditDateFull(invitation.expiresAt, 'UTC')
										})}
									</p>
								</div>
								<Button
									variant="outline"
									size="sm"
									disabled={pending || cooldown.active}
									onclick={() => (revoking = invitation)}
								>
									{m.workspace_invites_revoke()}
								</Button>
							</li>
						{/each}
					</ul>
				{:else}
					<p class="text-muted-foreground">{m.workspace_invites_none()}</p>
				{/if}
			</div>
		{/if}
	</Card.Content>
</Card.Root>

<AlertDialog.Root
	open={revoking !== null}
	onOpenChange={(open) => {
		if (!open && !pending) revoking = null;
	}}
>
	<AlertDialog.Content>
		{#if revoking}
			{@const invitation = revoking}
			<AlertDialog.Header>
				<AlertDialog.Title>{m.workspace_invites_revoke()}</AlertDialog.Title>
				<AlertDialog.Description class="wrap-anywhere">
					{m.workspace_invites_confirm({ email: invitation.email, workspace: workspace.name })}
				</AlertDialog.Description>
			</AlertDialog.Header>
			<AlertDialog.Footer>
				<AlertDialog.Cancel disabled={pending}>{m.common_cancel()}</AlertDialog.Cancel>
				<AlertDialog.Action
					disabled={pending || cooldown.active}
					onclick={(e) => save(e, invitation)}
				>
					{cooldown.active
						? m.common_waitSeconds({ seconds: cooldown.remaining })
						: m.workspace_invites_revoke()}
				</AlertDialog.Action>
			</AlertDialog.Footer>
		{/if}
	</AlertDialog.Content>
</AlertDialog.Root>
