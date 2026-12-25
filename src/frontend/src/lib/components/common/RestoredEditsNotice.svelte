<script lang="ts">
	import * as Alert from '#lib/components/ui/alert';
	import { Button } from '#lib/components/ui/button';
	import { History } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		onDiscard: () => void;
	}

	let { onDiscard }: Props = $props();
</script>

<Alert.Root role="status">
	<History class="h-4 w-4" aria-hidden="true" />
	<Alert.Description class="flex flex-col gap-2 sm:flex-row sm:items-center sm:justify-between">
		<span class="min-w-0">{m.common_editsRestored()}</span>
		<Button
			type="button"
			variant="outline"
			class="min-h-11 w-full shrink-0 sm:w-auto"
			onclick={onDiscard}
		>
			{m.common_discardChanges()}
		</Button>
	</Alert.Description>
</Alert.Root>
