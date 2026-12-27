<script lang="ts">
	import { onMount } from 'svelte';
	import { browserClient } from '#lib/api';
	import { Button } from '#lib/components/ui/button';
	import { Badge } from '#lib/components/ui/badge';
	import { formatAuditDateFull } from '#lib/utils';
	import type { WorkspaceDiagnosticSummary } from '#lib/types';
	import * as m from '#lib/paraglide/messages';

	let {
		grantId,
		tenantId,
		expiresAt,
		pending,
		onEnd,
		onExpire
	}: {
		grantId: string;
		tenantId: string;
		expiresAt: string;
		pending: boolean;
		onEnd: () => void;
		onExpire: () => void;
	} = $props();

	let summary = $state<WorkspaceDiagnosticSummary | null>(null);
	let counts = $derived(
		summary
			? [
					[m.workspace_support_members(), summary.memberCount],
					[m.workspace_support_suspended_members(), summary.suspendedMemberCount],
					[m.workspace_support_owners(), summary.ownerCount],
					[m.workspace_support_suspended_owners(), summary.suspendedOwnerCount],
					[m.workspace_support_eligible(), summary.recoverableOwnerCount]
				]
			: []
	);
	let failed = $state(false);
	let request: AbortController | undefined;

	function clear() {
		request?.abort();
		summary = null;
		failed = false;
	}

	async function read() {
		clear();
		if (document.hidden) return;
		if (Date.parse(expiresAt) <= Date.now()) return onExpire();
		const controller = new AbortController();
		request = controller;
		try {
			const { data, response } = await browserClient.GET(
				'/api/v1/admin/workspace-support/{grantId}',
				{
					params: { path: { grantId } },
					signal: controller.signal
				}
			);
			if (controller.signal.aborted) return;
			if (
				response.ok &&
				data?.grantId === grantId &&
				data.tenantId === tenantId &&
				Date.parse(data.expiresAt) === Date.parse(expiresAt) &&
				Date.parse(expiresAt) > Date.now()
			) {
				summary = data;
			} else {
				failed = true;
			}
		} catch {
			if (!controller.signal.aborted) failed = true;
		}
	}

	onMount(() => {
		void read();
		const deadline = setTimeout(
			() => {
				clear();
				onExpire();
			},
			Math.max(0, Date.parse(expiresAt) - Date.now())
		);
		return () => {
			clearTimeout(deadline);
			clear();
		};
	});
</script>

<svelte:document onvisibilitychange={read} />
<svelte:window onpagehide={clear} />

<div class="min-w-0 space-y-3 text-sm wrap-anywhere" aria-live="polite">
	{#if summary}
		<div class="flex flex-wrap items-center gap-2">
			<h3 class="font-semibold">{summary.name}</h3>
			{#if summary.status === 'Suspended'}
				<Badge variant="secondary">{m.workspace_catalog_suspended()}</Badge>
			{:else if summary.recoverableOwnerCount > 0}
				<Badge variant="successSoft">{m.workspace_catalog_active()}</Badge>
			{/if}
			{#if summary.recoverableOwnerCount === 0}
				<Badge variant="warning">{m.workspace_support_frozen_label()}</Badge>
			{/if}
		</div>
	{/if}
	<p class="font-mono text-xs text-muted-foreground">{tenantId}</p>
	{#if summary}
		<dl class="divide-y border-y">
			{#each counts as [label, value] (label)}
				<div class="flex items-center justify-between gap-3 py-2">
					<dt>{label}</dt>
					<dd class="font-semibold tabular-nums">{value}</dd>
				</div>
			{/each}
		</dl>
		{#if summary.recoverableOwnerCount === 0}
			<p class="font-medium">{m.workspace_support_frozen()}</p>
		{/if}
	{:else if failed}
		<p>{m.workspace_support_failed()}</p>
	{:else}
		<p>{m.workspace_support_checking()}</p>
	{/if}
	<p class="font-medium">
		{m.workspace_support_expires({ date: formatAuditDateFull(expiresAt, 'UTC') })}
	</p>
	<p class="text-muted-foreground">{m.workspace_support_dismiss()}</p>
</div>
<div class="flex flex-wrap justify-end gap-2">
	<Button variant="outline" disabled={pending || (!failed && !summary)} onclick={read}>
		{m.workspace_support_reload()}
	</Button>
	<Button
		disabled={pending}
		onclick={() => {
			clear();
			onEnd();
		}}
	>
		{m.workspace_support_exit()}
	</Button>
</div>
