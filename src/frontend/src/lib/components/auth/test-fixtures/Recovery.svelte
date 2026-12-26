<script lang="ts">
	import * as Tooltip from '#lib/components/ui/tooltip';
	import LoginForm from '../LoginForm.svelte';
	import ResetPasswordForm from '../ResetPasswordForm.svelte';
	interface Props {
		invited?: boolean;
	}
	let { invited = false }: Props = $props();
</script>

<Tooltip.Provider>
	{#if invited}<ResetPasswordForm token="" {invited} />{:else}<LoginForm />{/if}
</Tooltip.Provider>
