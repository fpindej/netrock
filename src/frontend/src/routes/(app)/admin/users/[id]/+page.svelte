<script lang="ts">
	import { PageHeader } from '#lib/components/common';
	import { UserDetailCards } from '#lib/components/admin';
	import { EyeOff } from '@lucide/svelte';
	import { getUserDisplayName, hasPermission, Permissions } from '#lib/utils';
	import { setDynamicLabel, clearDynamicLabel } from '#lib/state/breadcrumb.svelte.ts';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();

	let piiMasked = $derived(!hasPermission(data.user, Permissions.Users.ViewPii));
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

{#key data.adminUser.id}
	<UserDetailCards
		user={data.adminUser}
		assignment={data.assignment}
		recovery={data.recovery}
		currentUser={data.user}
	>
		{#snippet header()}
			<PageHeader title={displayName}>
				{#snippet meta()}
					{#if piiMasked}
						<p class="inline-flex items-center gap-1.5 text-sm text-muted-foreground italic">
							<EyeOff class="h-3.5 w-3.5" aria-hidden="true" />
							{m.admin_pii_emailMasked()}
						</p>
					{:else if displayName !== data.adminUser.email}
						<p class="text-sm [overflow-wrap:anywhere] text-muted-foreground">
							{data.adminUser.email}
						</p>
					{/if}
				{/snippet}
			</PageHeader>
		{/snippet}
	</UserDetailCards>
{/key}
