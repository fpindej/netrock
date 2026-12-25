<script lang="ts">
	import * as m from '#lib/paraglide/messages';

	interface Props {
		id: string;
		message: string;
	}

	let { id, message }: Props = $props();
</script>

<p class="flex flex-wrap items-center gap-x-2 text-xs text-muted-foreground">
	<span {id}>{message}</span>
	<a
		href="#newPassword"
		class="inline-flex min-h-11 items-center font-medium text-primary hover:underline"
	>
		{m.settings_setPassword_title()}
	</a>
</p>
