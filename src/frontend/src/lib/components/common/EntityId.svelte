<script lang="ts">
	import { Copy } from '@lucide/svelte';
	import { Button } from '#lib/components/ui/button';
	import { toast } from '#lib/components/ui/sonner';
	import * as m from '#lib/paraglide/messages';

	interface Props {
		label: string;
		value: string;
		/** Lists use a short reference. Details and confirmations show the exact value. */
		compact?: boolean;
	}

	let { label, value, compact = false }: Props = $props();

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
		<details class="min-w-0 text-xs text-muted-foreground">
			<summary
				class="w-fit cursor-pointer rounded-sm py-1.5 hover:text-foreground pointer-coarse:py-3.5"
			>
				{label}
				<bdi dir="ltr" class="font-mono">{value.length > 8 ? '…' : ''}{value.slice(-8)}</bdi>
			</summary>
			{@render exact()}
		</details>
	{/key}
{:else}
	{@render exact()}
{/if}
