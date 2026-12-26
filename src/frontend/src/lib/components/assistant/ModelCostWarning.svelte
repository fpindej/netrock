<script lang="ts">
	import { TriangleAlert } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';

	let { model }: { model?: string } = $props();
	// Advisory only. Model authorization is enforced separately by the API.
	const higherCost = ['gpt-5.4', 'claude-sonnet-4-6', 'claude-opus-4-6'];
</script>

{#if model && higherCost.includes(model)}
	<p role="status" class="flex shrink-0 items-start gap-2 text-sm text-foreground">
		<TriangleAlert class="mt-0.5 size-4 shrink-0" aria-hidden="true" />
		{m.assistant_model_costWarning()}
	</p>
{/if}
