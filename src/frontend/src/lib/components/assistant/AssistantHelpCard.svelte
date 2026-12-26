<script lang="ts">
	import * as Card from '#lib/components/ui/card';
	import * as m from '#lib/paraglide/messages';
	import AssistantHelp from './AssistantHelp.svelte';

	interface Props {
		/** Localized name of the page hosting the card, sent as removable context. */
		routeLabel?: string;
	}

	let { routeLabel }: Props = $props();
</script>

<Card.Root>
	<Card.Header>
		<Card.Title>{m.assistant_help_title()}</Card.Title>
		<Card.Description>{m.assistant_help_description()}</Card.Description>
	</Card.Header>
	<Card.Content>
		<AssistantHelp {routeLabel} />
	</Card.Content>
</Card.Root>
