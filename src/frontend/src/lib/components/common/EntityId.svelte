<script lang="ts">
	import { Copy } from '@lucide/svelte';
	import { Button } from '#lib/components/ui/button';
	import { toast } from '#lib/components/ui/sonner';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		label: string;
		value: string;
		/** Keep technical references out of routine rows until requested. */
		compact?: boolean;
		/** Only needed for otherwise indistinguishable rows. */
		reference?: string;
		context?: string;
	}

	let { label, value, compact = false, reference, context }: Props = $props();

	async function copy() {
		try {
			await navigator.clipboard.writeText(value);
			toast.success(m.entity_id_copied());
		} catch {
			toast.error(m.entity_id_select());
		}
	}
</script>

{#snippet exact()}
	<span class="inline-flex max-w-full items-center gap-1 align-middle">
		<bdi dir="ltr" class="min-w-0 font-mono text-xs leading-5 wrap-anywhere select-all">
			{value}
		</bdi>
		<Button
			variant="ghost"
			size="icon-sm"
			class="text-muted-foreground"
			aria-label={m.entity_id_copy({ label })}
			title={m.entity_id_copy({ label })}
			onclick={copy}
		>
			<Copy aria-hidden="true" />
		</Button>
	</span>
{/snippet}

{#if compact}
	{#key value}
		<details class="group/id min-w-0 text-xs text-muted-foreground">
			<summary
				class="w-fit cursor-pointer rounded-sm py-2 hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring pointer-coarse:py-3.5"
			>
				{label}
				{#if context}<span class="sr-only"> · {context}</span>{/if}
				{#if reference}
					<bdi dir="ltr" class="font-mono wrap-anywhere group-open/id:hidden">{reference}</bdi>
				{/if}
			</summary>
			{@render exact()}
		</details>
	{/key}
{:else}
	{@render exact()}
{/if}
