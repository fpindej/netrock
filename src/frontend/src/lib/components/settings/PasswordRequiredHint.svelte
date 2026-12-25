<script lang="ts">
	import * as m from '#lib/paraglide/messages';

	interface Props {
		/** Referenced by `aria-describedby` on the buttons this hint explains. */
		id: string;
		message: string;
	}

	let { id, message }: Props = $props();
</script>

<!-- The link targets the first field of SetPasswordForm, so following it scrolls there and focuses it. -->
<p class="flex flex-wrap items-center gap-x-2 text-xs text-muted-foreground">
	<span {id}>{message}</span>
	<a
		href="#newPassword"
		class="inline-flex min-h-11 items-center font-medium text-primary hover:underline"
	>
		{m.settings_setPassword_title()}
	</a>
</p>
