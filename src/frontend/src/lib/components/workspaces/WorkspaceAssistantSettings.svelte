<script lang="ts">
	import { onDestroy, untrack } from 'svelte';
	import { refreshAll } from '$app/navigation';
	import { browserClient, handleMutationError } from '#lib/api';
	import { createCooldown } from '#lib/state';
	import * as Card from '#lib/components/ui/card';
	import { Button } from '#lib/components/ui/button';
	import { Input } from '#lib/components/ui/input';
	import { Label } from '#lib/components/ui/label';
	import { Switch } from '#lib/components/ui/switch';
	import { toast } from '#lib/components/ui/sonner';
	import type { WorkspaceAssistantPolicy } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	let { tenantId, policy }: { tenantId: string; policy: WorkspaceAssistantPolicy } = $props();
	// The parent keys the entire form by workspace, original membership and revision.
	const original = untrack(() => policy);
	let enabled = $state(original.isEnabled);
	let personal = $state(original.personalKeysEnabled);
	let history = $state(original.historyEnabled);
	let workspace = $state(String(original.workspaceLimit ?? ''));
	let member = $state(String(original.memberLimit ?? ''));
	let pending = $state(false);
	const lifetime = new AbortController();
	onDestroy(() => lifetime.abort());
	const cooldown = createCooldown();

	function limit(value: string) {
		if (value === '') return null;
		return /^[0-9]+$/.test(value) && Number(value) <= 1_000_000 ? Number(value) : undefined;
	}
	let workspaceLimit = $derived(limit(workspace));
	let memberLimit = $derived(limit(member));
	let invalid = $derived(workspaceLimit === undefined || memberLimit === undefined);
	let total = $derived(
		Math.min(policy.workspaceCeiling, workspaceLimit ?? policy.workspaceCeiling)
	);
	let perMember = $derived(
		Math.min(policy.memberCeiling, memberLimit ?? policy.memberCeiling, total)
	);
	let changed = $derived(
		enabled !== original.isEnabled ||
			personal !== original.personalKeysEnabled ||
			history !== original.historyEnabled ||
			workspaceLimit !== original.workspaceLimit ||
			memberLimit !== original.memberLimit
	);

	async function save(event: SubmitEvent) {
		event.preventDefault();
		if (
			pending ||
			!changed ||
			cooldown.active ||
			workspaceLimit === undefined ||
			memberLimit === undefined
		)
			return;
		pending = true;
		let refresh = true;
		try {
			const { response, error } = await browserClient.PUT('/api/v1/t/{tenantId}/assistant/policy', {
				params: { path: { tenantId } },
				body: {
					expectedMembershipId: original.membershipId,
					expectedRevision: original.revision,
					isEnabled: enabled,
					personalKeysEnabled: personal,
					historyEnabled: history,
					workspaceLimit,
					memberLimit
				},
				signal: lifetime.signal
			});
			if (lifetime.signal.aborted) return;
			if (response.ok) toast.success(m.admin_assistant_saved());
			else {
				handleMutationError(response, error, { cooldown, fallback: m.workspace_unknown() });
				refresh = response.status !== 400 && response.status !== 429;
			}
		} catch {
			if (lifetime.signal.aborted) return;
			toast.error(m.workspace_unknown());
		} finally {
			try {
				if (refresh && !lifetime.signal.aborted) await refreshAll();
			} finally {
				pending = false;
			}
		}
	}
</script>

<form class="max-w-6xl space-y-5" onsubmit={save}>
	<div class="grid min-w-0 gap-5 @min-[54rem]:grid-cols-2">
		<Card.Root>
			<Card.Header>
				<Card.Title>{m.workspace_policy_title()}</Card.Title>
				<Card.Description>{m.workspace_policy_hint()}</Card.Description>
			</Card.Header>
			<Card.Content>
				<div class="divide-y">
					<div class="flex min-h-12 items-center justify-between gap-4 py-2">
						<Label class="grow cursor-pointer leading-5" for="workspace-assistant">
							{m.workspace_policy_enabled()}
						</Label>
						<Switch id="workspace-assistant" bind:checked={enabled} disabled={pending} />
					</div>
					<div class="flex min-h-12 items-center justify-between gap-4 py-2">
						<Label class="grow cursor-pointer leading-5" for="workspace-personal">
							{m.workspace_policy_personal()}
						</Label>
						<Switch id="workspace-personal" bind:checked={personal} disabled={pending} />
					</div>
					<div class="flex min-h-12 items-center justify-between gap-4 py-2">
						<Label class="grow cursor-pointer leading-5" for="workspace-history">
							{m.workspace_policy_history()}
						</Label>
						<Switch
							id="workspace-history"
							aria-describedby="history-policy"
							bind:checked={history}
							disabled={pending}
						/>
					</div>
				</div>
				<p id="history-policy" class="mt-3 text-sm text-muted-foreground" aria-live="polite">
					{!policy.deploymentHistoryEnabled
						? m.workspace_history_deployment()
						: policy.historyEnabled
							? m.workspace_history_enabled()
							: m.workspace_history_disabled()}
				</p>
				<p class="mt-3 text-sm text-muted-foreground">{m.workspace_policy_off()}</p>
			</Card.Content>
		</Card.Root>
		<Card.Root>
			<Card.Header>
				<Card.Title>{m.admin_assistant_limits()}</Card.Title>
				<Card.Description>{m.workspace_policy_limits()}</Card.Description>
			</Card.Header>
			<Card.Content class="space-y-4">
				<div class="grid gap-4 @min-[32rem]:grid-cols-2">
					<div class="space-y-2">
						<Label for="workspace-limit">{m.workspace_policy_workspace()}</Label>
						<Input
							id="workspace-limit"
							inputmode="numeric"
							placeholder={m.workspace_policy_inherit()}
							bind:value={workspace}
							disabled={pending}
							aria-invalid={workspaceLimit === undefined}
							aria-describedby={invalid ? 'policy-invalid' : 'policy-effective'}
						/>
					</div>
					<div class="space-y-2">
						<Label for="member-limit">{m.workspace_policy_member()}</Label>
						<Input
							id="member-limit"
							inputmode="numeric"
							placeholder={m.workspace_policy_inherit()}
							bind:value={member}
							disabled={pending}
							aria-invalid={memberLimit === undefined}
							aria-describedby={invalid ? 'policy-invalid' : 'policy-effective'}
						/>
					</div>
				</div>
				{#if invalid}
					<p id="policy-invalid" class="text-sm text-destructive" role="alert">
						{m.workspace_policy_invalid()}
					</p>
				{:else}
					<p class="text-sm font-medium" id="policy-effective" aria-live="polite">
						{#if !enabled}
							{m.workspace_policy_disabled()}
						{:else if total === 0 || perMember === 0}
							{m.workspace_policy_blocked()}
						{:else}
							{m.workspace_policy_effective({ total, member: perMember })}
						{/if}
					</p>
				{/if}
				<p class="text-sm text-muted-foreground">{m.workspace_policy_reset()}</p>
			</Card.Content>
		</Card.Root>
	</div>
	<div class="flex justify-end">
		<Button type="submit" disabled={!changed || pending || cooldown.active || invalid}>
			{m.workspace_policy_save()}
		</Button>
	</div>
</form>
