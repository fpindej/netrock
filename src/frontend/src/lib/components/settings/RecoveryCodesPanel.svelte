<script lang="ts" module>
	/**
	 * For the Dialog.Content around the panel: tighter on phones and wider in short landscape, so ten
	 * codes and every action fit a 320x568 and a 568x320 screen without scrolling.
	 */
	export const RECOVERY_CODES_DIALOG_CLASS =
		'gap-3 p-4 sm:gap-4 sm:p-6 landscape-short:max-w-xl landscape-short:gap-2 landscape-short:p-4';
</script>

<script lang="ts">
	import { onMount } from 'svelte';
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Checkbox } from '#lib/components/ui/checkbox';
	import { Label } from '#lib/components/ui/label';
	import { toast } from '#lib/components/ui/sonner';
	import * as m from '#lib/paraglide/messages';
	import type { RecoveryCodes } from '#lib/state';
	import { Check, Copy, Download } from '@lucide/svelte';

	interface Props {
		recovery: RecoveryCodes;
		onDone: () => void;
	}

	let { recovery, onDone }: Props = $props();

	let codesRef = $state<HTMLElement | null>(null);

	// The panel replaces the form that had focus, so move focus to the codes
	onMount(() => codesRef?.focus());

	async function copy() {
		try {
			await recovery.copy();
			toast.success(m.settings_twoFactor_codesCopied());
		} catch {
			toast.error(m.settings_twoFactor_copyFailed());
		}
	}

	function download() {
		try {
			recovery.download();
		} catch {
			toast.error(m.settings_twoFactor_downloadFailed());
		}
	}
</script>

<div class="space-y-2 sm:space-y-3 landscape-short:space-y-2">
	<ul
		bind:this={codesRef}
		tabindex="-1"
		aria-label={m.settings_twoFactor_recoveryCodesLabel()}
		class="grid grid-cols-2 gap-1.5 rounded-md outline-none focus-visible:ring-[3px] focus-visible:ring-ring/50 sm:gap-2 landscape-short:grid-cols-5"
	>
		{#each recovery.codes as code (code)}
			<li
				class="rounded-md bg-muted px-1 py-1 text-center font-mono text-sm sm:py-1.5 landscape-short:text-xs"
			>
				{code}
			</li>
		{/each}
	</ul>

	<div class="grid grid-cols-1 gap-2 sm:grid-cols-2 landscape-short:grid-cols-2">
		<Button variant="outline" class="min-h-11 w-full" onclick={copy}>
			{#if recovery.copied}
				<Check />
			{:else}
				<Copy />
			{/if}
			{m.settings_twoFactor_copyAll()}
		</Button>
		<Button variant="outline" class="min-h-11 w-full" onclick={download}>
			{#if recovery.downloaded}
				<Check />
			{:else}
				<Download />
			{/if}
			{m.settings_twoFactor_download()}
		</Button>
	</div>

	<Label for="recoveryCodesSaved" class="flex min-h-11 items-center gap-3 text-sm font-normal">
		<Checkbox id="recoveryCodesSaved" bind:checked={recovery.confirmed} />
		{m.settings_twoFactor_codesSavedConfirm()}
	</Label>
</div>

<Dialog.Footer>
	<Button class="min-h-11 w-full" disabled={!recovery.saved} onclick={onDone}>
		{m.settings_twoFactor_done()}
	</Button>
</Dialog.Footer>
