<!-- The assistant as a page card, for pages that offer help inline. -->
<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import AssistantHelp from './AssistantHelp.svelte';

	interface Props {
		/** Localized name of the page hosting the card, sent as removable context. */
		routeLabel?: string;
	}

	let { routeLabel }: Props = $props();
</script>

<Card.Root class="p-5 sm:p-6">
	<AssistantHelp {routeLabel} />
</Card.Root>
