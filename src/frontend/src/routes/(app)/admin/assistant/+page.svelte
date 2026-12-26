<script lang="ts">
	import { PageHeader, WorkspaceGrid } from '#lib/components/common';
	import { AssistantSwitchCard } from '#lib/components/assistant';
	import * as Card from '#lib/components/ui/card';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminAssistant_title() })}</title>
	<meta name="description" content={m.meta_adminAssistant_description()} />
</svelte:head>

<WorkspaceGrid>
	{#snippet header()}
		<PageHeader title={m.admin_assistant_title()} description={m.admin_assistant_description()} />
	{/snippet}
	{#snippet primary()}<AssistantSwitchCard settings={data.settings} />{/snippet}
	{#snippet secondary()}
		<Card.Root>
			<Card.Header>
				<Card.Title>
					<h2 class="text-base font-semibold">{m.admin_assistant_dataSentTitle()}</h2>
				</Card.Title>
				<Card.Description>{m.admin_assistant_dataSent()}</Card.Description>
			</Card.Header>
		</Card.Root>
	{/snippet}
</WorkspaceGrid>
