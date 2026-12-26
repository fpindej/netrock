<script lang="ts">
	import { Sparkles } from '@lucide/svelte';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';
	import { useAssistant } from './context';
	const assistant = useAssistant();
</script>

{#if assistant?.available}
	<Button
		variant="outline"
		aria-haspopup="dialog"
		aria-expanded={assistant.open}
		class="min-h-11 shrink-0 rounded-full bg-card px-4 shadow-card"
		onclick={() => assistant.show()}
	>
		<Sparkles class="size-4 text-primary" aria-hidden="true" />{m.assistant_help_open()}
	</Button>
{/if}
