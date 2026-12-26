<script lang="ts">
	import { PageHeader } from '#lib/components/common';
	import { AssistantSwitchCard } from '#lib/components/assistant';
	import * as m from '#lib/paraglide/messages';
	import type { PageData } from './$types';

	let { data }: { data: PageData } = $props();
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_adminAssistant_title() })}</title>
	<meta name="description" content={m.meta_adminAssistant_description()} />
</svelte:head>

<div class="space-y-6">
	<PageHeader title={m.admin_assistant_title()} description={m.admin_assistant_description()} />
	<div class="max-w-2xl">
		<AssistantSwitchCard settings={data.settings} />
	</div>
</div>
