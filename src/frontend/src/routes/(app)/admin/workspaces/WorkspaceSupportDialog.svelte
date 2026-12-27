<script lang="ts">
	import { onDestroy, onMount } from 'svelte';
	import { browserClient, handleMutationError } from '#lib/api';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { toast } from '#lib/components/ui/sonner';
	import { createCooldown } from '#lib/state';
	import type { WorkspaceEntry, WorkspaceSupportGrant } from '#lib/types';
	import { formatAuditDateFull } from '#lib/utils';
	import * as m from '#lib/paraglide/messages';
	import WorkspaceDiagnostics from './WorkspaceDiagnostics.svelte';

	let {
		entry,
		actorId,
		trigger,
		onDismiss
	}: {
		entry: WorkspaceEntry | null;
		actorId: string;
		trigger: HTMLElement;
		onDismiss: () => void;
	} = $props();

	const reasons = {
		SupportRequest: m.workspace_support_request,
		OwnerRecovery: m.workspace_support_recovery,
		SecurityIncident: m.workspace_support_security,
		LifecycleReview: m.workspace_support_lifecycle
	};
	let reason = $state<keyof typeof reasons>();
	let open = $state(true);
	let pending = $state(false);
	let failed = $state(false);
	let grants = $state<WorkspaceSupportGrant[] | null>(null);
	let revokeId = $state<string | null>(null);
	let selected = $state<{ grantId: string; tenantId: string; expiresAt: string } | null>(null);
	let mine = $derived(grants?.find((grant) => grant.operatorUserId === actorId));
	const lifetime = new AbortController();
	const { signal } = lifetime;
	const cooldown = createCooldown();
	onDestroy(() => lifetime.abort());

	async function review() {
		selected = null;
		grants = null;
		revokeId = null;
		failed = false;
		try {
			const { data, response } = await browserClient.GET('/api/v1/admin/workspace-support', {
				signal
			});
			if (signal.aborted) return;
			if (
				response.ok &&
				Array.isArray(data) &&
				data.every(
					(g) => Object.hasOwn(reasons, g.reason) && Number.isFinite(Date.parse(g.expiresAt))
				)
			) {
				grants = data.filter((g) => Date.parse(g.expiresAt) > Date.now());
				return;
			}
		} catch {
			if (signal.aborted) return;
		}
		failed = true;
	}

	onMount(() => {
		void review();
	});

	// Keep an expired grant from blocking the next start or staying actionable in the review list.
	$effect(() => {
		if (!open || selected || pending || !grants?.length) return;
		const deadline = Math.min(...grants.map((g) => Date.parse(g.expiresAt)));
		const timer = setTimeout(() => void review(), Math.max(0, deadline - Date.now()));
		return () => clearTimeout(timer);
	});

	async function start() {
		if (pending || cooldown.active || !reason || !entry || !grants || mine) return;
		pending = true;
		try {
			const { data, response, error } = await browserClient.POST(
				'/api/v1/admin/workspaces/{id}/support',
				{
					params: { path: { id: entry.id } },
					body: { reason },
					signal
				}
			);
			if (signal.aborted) return;
			if (
				response.ok &&
				data?.tenantId === entry.id &&
				data.id &&
				Date.parse(data.expiresAt) > Date.now()
			) {
				selected = { grantId: data.id, tenantId: data.tenantId, expiresAt: data.expiresAt };
				return;
			}
			handleMutationError(response, error, {
				cooldown,
				fallback: m.workspace_support_failed()
			});
		} catch {
			if (signal.aborted) return;
			toast.error(m.workspace_support_failed());
		} finally {
			pending = false;
		}
		await review();
	}

	async function end(grantId: string, own: boolean) {
		if (pending || cooldown.active || (!own && revokeId !== grantId)) return;
		pending = true;
		try {
			const options = { params: { path: { grantId } }, signal };
			const { response, error } = own
				? await browserClient.POST('/api/v1/account/workspace-support/{grantId}/exit', options)
				: await browserClient.POST('/api/v1/admin/workspace-support/{grantId}/revoke', options);
			if (signal.aborted) return;
			if (response.status === 204) {
				toast.success(m.workspace_support_ended());
				if (own) {
					open = false;
					return;
				}
			} else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_support_failed() });
			}
		} catch {
			if (signal.aborted) return;
			toast.error(m.workspace_support_failed());
		} finally {
			pending = false;
		}
		await review();
	}
</script>

<Dialog.Root
	{open}
	onOpenChange={(value) => {
		if (!pending) open = value;
	}}
	onOpenChangeComplete={(value) => {
		if (!value) onDismiss();
	}}
>
	<Dialog.Content
		showCloseButton={!pending}
		escapeKeydownBehavior={pending ? 'ignore' : 'close'}
		interactOutsideBehavior={pending ? 'ignore' : 'close'}
		onCloseAutoFocus={(event) => {
			if (trigger.isConnected) {
				event.preventDefault();
				trigger.focus();
			}
		}}
	>
		<Dialog.Header>
			<Dialog.Title class="pe-5">
				{selected ? m.workspace_support_diagnostics() : m.workspace_support_title()}
			</Dialog.Title>
			<Dialog.Description>
				{entry && !mine && !selected
					? m.workspace_support_hint()
					: m.workspace_support_review_hint()}
			</Dialog.Description>
		</Dialog.Header>
		{#if selected}
			{#key selected.grantId}
				<WorkspaceDiagnostics
					{...selected}
					pending={pending || cooldown.active}
					onEnd={() => selected && void end(selected.grantId, true)}
					onExpire={() => {
						if (!pending) void review();
					}}
				/>
			{/key}
		{:else if failed}
			<p role="alert" class="text-sm">{m.workspace_support_failed()}</p>
			<Button variant="outline" onclick={review}>{m.workspace_support_reload()}</Button>
		{:else if !grants}
			<p role="status" class="text-sm">{m.workspace_support_checking()}</p>
		{:else if entry && !mine}
			<div class="min-w-0 text-sm wrap-anywhere">
				<p class="font-semibold">{entry.name}</p>
				<p class="font-mono text-xs text-muted-foreground">{entry.id}</p>
			</div>
			<fieldset disabled={pending} class="min-w-0 text-sm">
				<legend class="mb-1 font-medium">{m.workspace_support_reason()}</legend>
				{#each Object.entries(reasons) as [key, label] (key)}
					<label class="flex min-h-11 cursor-pointer items-center gap-3">
						<input
							type="radio"
							name="support-reason"
							class="size-4 accent-primary"
							value={key}
							bind:group={reason}
						/>
						{label()}
					</label>
				{/each}
			</fieldset>
			<Dialog.Footer>
				<Button variant="outline" disabled={pending} onclick={() => (open = false)}>
					{m.common_cancel()}
				</Button>
				<Button disabled={!reason || pending || cooldown.active} onclick={start}>
					{m.workspace_support_start()}
				</Button>
			</Dialog.Footer>
		{:else}
			{#if entry && mine}
				<p class="text-sm">{m.workspace_support_busy()}</p>
			{/if}
			<ul class="min-w-0 divide-y text-sm">
				{#each entry && mine ? [mine] : grants as grant (grant.id)}
					{@const own = grant.operatorUserId === actorId}
					<li class="space-y-2 py-4 wrap-anywhere first:pt-0 last:pb-0">
						<h3 class="font-semibold">
							{reasons[grant.reason as keyof typeof reasons]()} · {own
								? m.workspace_support_mine()
								: m.workspace_support_operator()}
						</h3>
						{#if !own}
							<p class="font-mono text-xs text-muted-foreground">{grant.operatorUserId}</p>
						{/if}
						<p>
							{m.workspace_support_workspace()}
							<span class="block font-mono text-xs text-muted-foreground">{grant.tenantId}</span>
						</p>
						<p>
							{m.workspace_support_expires({ date: formatAuditDateFull(grant.expiresAt, 'UTC') })}
						</p>
						{#if own && !grant.canInspect}
							<p class="text-muted-foreground">{m.workspace_support_other_session()}</p>
						{/if}
						{#if revokeId === grant.id}
							<p role="alert" class="font-medium">{m.workspace_support_confirm()}</p>
						{/if}
						<div class="flex flex-wrap gap-2">
							{#if own}
								{#if grant.canInspect}
									<Button
										disabled={pending}
										onclick={() =>
											(selected = {
												grantId: grant.id,
												tenantId: grant.tenantId,
												expiresAt: grant.expiresAt
											})}
									>
										{m.workspace_support_view()}
									</Button>
								{/if}
								<Button
									variant="outline"
									disabled={pending || cooldown.active}
									onclick={() => end(grant.id, true)}
								>
									{m.workspace_support_exit()}
								</Button>
							{:else if revokeId === grant.id}
								<Button variant="outline" disabled={pending} onclick={() => (revokeId = null)}>
									{m.common_cancel()}
								</Button>
								<Button
									variant="destructive"
									disabled={pending || cooldown.active}
									onclick={() => end(grant.id, false)}
								>
									{m.workspace_support_revoke()}
								</Button>
							{:else}
								<Button variant="outline" disabled={pending} onclick={() => (revokeId = grant.id)}>
									{m.workspace_support_revoke()}
								</Button>
							{/if}
						</div>
					</li>
				{:else}
					<li role="status">{m.workspace_support_none()}</li>
				{/each}
			</ul>
		{/if}
		{#if cooldown.active}
			<p role="status" class="text-sm">{m.common_waitSeconds({ seconds: cooldown.remaining })}</p>
		{/if}
	</Dialog.Content>
</Dialog.Root>
