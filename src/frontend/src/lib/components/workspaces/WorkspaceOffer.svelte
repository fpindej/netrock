<script lang="ts">
	import { Crown, Mail } from '@lucide/svelte';
	import { EntityId } from '#lib/components/common';
	import { onDestroy } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import * as AlertDialog from '#lib/components/ui/alert-dialog';
	import { Button } from '#lib/components/ui/button';
	import { createCooldown } from '#lib/state';
	import { formatAuditDateFull } from '#lib/utils';
	import type { OwnerOffer, WorkspaceInvitation } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	type Props = { offer: OwnerOffer } | { invitation: WorkspaceInvitation };
	let props: Props & { reference?: string } = $props();
	const item = $derived('offer' in props ? props.offer : props.invitation);
	const offer = $derived('offer' in props ? props.offer : null);
	const name = $derived('offer' in props ? props.offer.name : props.invitation.workspaceName);
	const role = $derived(
		'invitation' in props ? (props.invitation.roleName ?? m.workspace_members_no_roles()) : ''
	);
	let open = $state(false);
	let pending = $state(false);
	let consumed = $state(false);
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();

	async function accept(event: MouseEvent) {
		event.preventDefault();
		if (pending || consumed || cooldown.active) return;
		pending = true;
		try {
			const signal = lifetime.signal;
			const { response, error } =
				'offer' in props
					? await browserClient.POST('/api/v1/account/workspaces/owner-offers/{offerId}/accept', {
							params: { path: { offerId: props.offer.id } },
							signal
						})
					: await browserClient.POST(
							'/api/v1/account/workspaces/invitations/{invitationId}/accept',
							{
								params: { path: { invitationId: props.invitation.id } },
								body: {
									expectedWorkspaceId: props.invitation.tenantId,
									expectedRoleId: props.invitation.roleId
								},
								signal
							}
						);
			if (lifetime.signal.aborted) return;
			if (response.status === 204) {
				consumed = true;
				toast.success(
					offer ? m.workspace_offer_accepted({ name }) : m.workspace_invite_joined({ name })
				);
			} else if (response.status === 404) {
				consumed = true;
				toast.error(m.workspace_offer_stale());
			} else if (response.status === 429 || response.status === 409) {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				return;
			} else toast.error(m.workspace_unknown());
		} catch {
			if (lifetime.signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			pending = false;
		}
		open = false;
		await refreshAll();
	}
</script>

<li class="flex flex-wrap items-center justify-between gap-4 py-4 first:pt-0 last:pb-0">
	<div class="min-w-0 space-y-1">
		<h3 class="flex items-start gap-2 font-semibold wrap-anywhere">
			{#if offer}<Crown
					class="mt-0.5 size-5 shrink-0 text-primary"
					aria-hidden="true"
				/>{:else}<Mail class="mt-0.5 size-5 shrink-0 text-primary" aria-hidden="true" />{/if}
			<bdi>{name}</bdi>
		</h3>
		<p class="text-sm wrap-anywhere text-muted-foreground">
			{!offer
				? m.workspace_invite_role({ role })
				: offer.isTransfer
					? m.workspace_offer_transfer()
					: offer.isRecovery
						? m.workspace_offer_recovery()
						: m.workspace_offer_first()}
		</p>
		<p class="text-xs text-muted-foreground">
			{m.workspace_offer_expires({
				date: formatAuditDateFull(item.expiresAt, 'UTC')
			})}
		</p>
		<EntityId
			compact
			label={m.workspace_id()}
			value={item.tenantId}
			context={name}
			reference={props.reference}
		/>
	</div>
	<AlertDialog.Root bind:open>
		<AlertDialog.Trigger>
			{#snippet child({ props })}
				<Button {...props} variant="outline" disabled={pending || consumed}>
					{m.workspace_offer_review()}
				</Button>
			{/snippet}
		</AlertDialog.Trigger>
		<AlertDialog.Content escapeKeydownBehavior={pending ? 'ignore' : 'close'}>
			<AlertDialog.Header>
				<AlertDialog.Title class="wrap-anywhere">
					{offer ? m.workspace_offer_confirm({ name }) : m.workspace_invite_confirm({ name })}
				</AlertDialog.Title>
				<AlertDialog.Description class="wrap-anywhere">
					{!offer
						? m.workspace_invite_detail({ role })
						: offer.isTransfer
							? m.workspace_offer_transfer_detail()
							: offer.isRecovery
								? m.workspace_offer_recovery_detail()
								: m.workspace_offer_first_detail()}
					<span class="mt-3 block font-mono text-xs wrap-anywhere">{item.tenantId}</span>
				</AlertDialog.Description>
			</AlertDialog.Header>
			<AlertDialog.Footer class="flex-col-reverse sm:flex-row">
				<AlertDialog.Cancel disabled={pending}>{m.common_cancel()}</AlertDialog.Cancel>
				<AlertDialog.Action onclick={accept} disabled={pending || consumed || cooldown.active}>
					{cooldown.active
						? m.common_waitSeconds({ seconds: cooldown.remaining })
						: offer
							? m.workspace_offer_accept()
							: m.workspace_invite_accept()}
				</AlertDialog.Action>
			</AlertDialog.Footer>
		</AlertDialog.Content>
	</AlertDialog.Root>
</li>
