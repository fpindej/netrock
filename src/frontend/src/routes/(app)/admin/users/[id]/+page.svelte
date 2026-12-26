<script lang="ts">
	import { PageHeader } from '#lib/components/common';
	import { UserDetailCards, AuditTrailCard } from '#lib/components/admin';
	import { EyeOff } from '@lucide/svelte';
	import { getUserDisplayName, hasPermission, Permissions } from '#lib/utils';
	import { setDynamicLabel, clearDynamicLabel } from '#lib/state/breadcrumb.svelte.ts';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let piiMasked = $derived(!hasPermission(data.user, Permissions.Users.ViewPii));
	// Without the role assignment the fetch is attempted, so the server's answer (a 403 or the
	// trail) decides what the card shows.
	let canViewAuditTrail = $derived(data.assignment?.canViewAuditTrail ?? true);

	let displayName = $derived(getUserDisplayName(data.adminUser));

	$effect(() => {
		setDynamicLabel(displayName);
		return () => clearDynamicLabel();
	});
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminUserDetail_title() })}</title>
	<meta name="description" content={m.meta_adminUserDetail_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={displayName}>
		{#snippet meta()}
			{#if piiMasked}
				<p class="inline-flex items-center gap-1.5 text-sm text-muted-foreground italic">
					<EyeOff class="h-3.5 w-3.5" aria-hidden="true" />
					{m.admin_pii_emailMasked()}
				</p>
			{:else if displayName !== data.adminUser.email}
				<p class="text-sm [overflow-wrap:anywhere] text-muted-foreground">{data.adminUser.email}</p>
			{/if}
		{/snippet}
	</PageHeader>

	<UserDetailCards user={data.adminUser} assignment={data.assignment} currentUser={data.user} />

	<AuditTrailCard userId={data.adminUser.id} canView={canViewAuditTrail} />
</div>
