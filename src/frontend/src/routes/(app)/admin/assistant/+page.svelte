<script lang="ts">
	import { AssistantConfiguration, AssistantSwitchCard } from '#lib/components/assistant';
	import { PageHeader } from '#lib/components/common';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminAssistant_title() })}</title>
	<meta name="description" content={m.meta_adminAssistant_description()} />
</svelte:head>

{#if data.settings.configuration}
	{#key data.settings.configuration.revision}
		<AssistantConfiguration settings={data.settings} config={data.settings.configuration} />
	{/key}
{:else}
	<div class="workspace-canvas">
		<PageHeader title={m.admin_assistant_title()} description={m.admin_assistant_description()} />
		<div class="max-w-3xl"><AssistantSwitchCard settings={data.settings} /></div>
	</div>
{/if}
