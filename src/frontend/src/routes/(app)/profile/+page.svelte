<script lang="ts">
	import { AssistantTrigger } from '#lib/components/assistant';
	import { PageHeader, WorkspaceGrid } from '#lib/components/common';
	import { ProfileForm, AccountDetails } from '#lib/components/profile';
	import type { PageData } from './$types';
	import * as m from '#lib/paraglide/messages';

	let { data }: { data: PageData } = $props();
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_profile_title() })}</title>
	<meta name="description" content={m.meta_profile_description()} />
</svelte:head>

<WorkspaceGrid>
	{#snippet header()}<PageHeader title={m.profile_title()} description={m.profile_description()}>
			{#snippet actions()}<AssistantTrigger />{/snippet}
		</PageHeader>{/snippet}
	{#snippet primary()}<ProfileForm user={data.user} />{/snippet}
	{#snippet secondary()}<AccountDetails user={data.user} />{/snippet}
</WorkspaceGrid>
