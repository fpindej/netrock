<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import JobErrorDetails from '../JobErrorDetails.svelte';

	interface Props {
		error: string;
	}

	let { error }: Props = $props();
</script>

<Dialog.Root open={true}>
	<Dialog.Content portalProps={{ disabled: true }}>
		<JobErrorDetails {error} startedAt="2026-01-02T03:04:05Z" />
	</Dialog.Content>
</Dialog.Root>
