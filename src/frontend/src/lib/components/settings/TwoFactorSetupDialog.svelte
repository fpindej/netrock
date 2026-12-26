<script lang="ts">
	import * as Dialog from '#lib/components/ui/dialog';
	import { Button } from '#lib/components/ui/button';
	import { Label } from '#lib/components/ui/label';
	import * as InputOTP from '#lib/components/ui/input-otp';
	import RecoveryCodesPanel, { RECOVERY_CODES_DIALOG_CLASS } from './RecoveryCodesPanel.svelte';
	import * as m from '#lib/paraglide/messages';
	import { browserClient, getErrorMessage, handleMutationError } from '#lib/api';
	import { toast } from '#lib/components/ui/sonner';
	import { createCooldown, createRecoveryCodes } from '#lib/state';
	import { cn } from '#lib/utils';
	import { Loader2, Copy, Check } from '@lucide/svelte';
	import QRCode from 'qrcode';

	interface Props {
		open: boolean;
		onEnabled: () => void;
	}

	let { open = $bindable(), onEnabled }: Props = $props();

	const uid = $props.id();
	const otpInputId = `${uid}-otp`;

	let isLoading = $state(false);
	let isVerifying = $state(false);
	let sharedKey = $state('');
	let qrDataUrl = $state('');
	let code = $state('');
	let keyCopied = $state(false);
	const recovery = createRecoveryCodes();
	const cooldown = createCooldown();

	// Also while a code is verified: the server may already have issued the recovery codes
	let locked = $derived(isVerifying || recovery.visible);

	$effect(() => {
		if (open) {
			const controller = new AbortController();
			fetchSetup(controller.signal);
			return () => controller.abort();
		} else {
			clearSetup();
			recovery.clear();
		}
	});

	function clearSetup() {
		code = '';
		sharedKey = '';
		qrDataUrl = '';
		keyCopied = false;
	}

	async function fetchSetup(signal: AbortSignal) {
		isLoading = true;
		try {
			const {
				response,
				data,
				error: apiError
			} = await browserClient.POST('/api/auth/two-factor/setup', { signal });
			signal.throwIfAborted();

			if (response.ok && data) {
				const qr = await QRCode.toDataURL(data.authenticatorUri, {
					width: 192,
					margin: 2,
					color: { dark: '#000000', light: '#ffffff' }
				});
				signal.throwIfAborted();
				sharedKey = data.sharedKey;
				qrDataUrl = qr;
			} else {
				toast.error(m.settings_twoFactor_setupError(), {
					description: getErrorMessage(apiError, '')
				});
				open = false;
			}
		} catch {
			if (signal.aborted) return;
			toast.error(m.settings_twoFactor_setupError());
			open = false;
		} finally {
			if (!signal.aborted) isLoading = false;
		}
	}

	function handleOtpComplete(value: string) {
		code = value;
		if (value.length === 6 && !isLoading && !cooldown.active) {
			verifyCode();
		}
	}

	async function verifyCode(e?: Event) {
		e?.preventDefault();
		if (isLoading || cooldown.active || code.length !== 6) return;
		isLoading = true;
		isVerifying = true;

		try {
			const {
				response,
				data,
				error: apiError
			} = await browserClient.POST('/api/auth/two-factor/verify-setup', {
				body: { code }
			});

			if (response.ok && data) {
				clearSetup();
				recovery.show(data.recoveryCodes);
				onEnabled();
			} else {
				handleMutationError(response, apiError, {
					cooldown,
					fallback: m.settings_twoFactor_verifyError(),
					onError() {
						toast.error(m.settings_twoFactor_verifyError(), {
							description: getErrorMessage(apiError, '')
						});
						code = '';
					}
				});
			}
		} catch {
			toast.error(m.settings_twoFactor_verifyError());
			code = '';
		} finally {
			isLoading = false;
			isVerifying = false;
		}
	}

	async function copyKey() {
		try {
			await navigator.clipboard.writeText(sharedKey);
			keyCopied = true;
			toast.success(m.settings_twoFactor_keyCopied());
			setTimeout(() => (keyCopied = false), 2000);
		} catch {
			toast.error(m.settings_twoFactor_copyFailed());
		}
	}
</script>

<Dialog.Root bind:open>
	<Dialog.Content
		class={cn(
			'max-h-[calc(100dvh-2rem)] overflow-y-auto wrap-anywhere sm:max-w-md',
			recovery.visible && RECOVERY_CODES_DIALOG_CLASS
		)}
		escapeKeydownBehavior={locked ? 'ignore' : 'close'}
		interactOutsideBehavior="ignore"
		showCloseButton={false}
	>
		<Dialog.Header>
			<Dialog.Title>
				{recovery.visible
					? m.settings_twoFactor_recoveryCodesTitle()
					: m.settings_twoFactor_setupTitle()}
			</Dialog.Title>
			<Dialog.Description class={recovery.visible ? 'landscape-short:sr-only' : undefined}>
				{recovery.visible
					? m.settings_twoFactor_recoveryCodesDescription()
					: m.settings_twoFactor_setupDescription()}
			</Dialog.Description>
		</Dialog.Header>

		{#if !recovery.visible}
			<div class="space-y-3 py-2">
				{#if isLoading && !qrDataUrl}
					<div class="flex justify-center py-8">
						<Loader2 class="h-8 w-8 animate-spin text-muted-foreground" />
					</div>
				{:else}
					<div class="space-y-2">
						<p class="text-sm text-muted-foreground">{m.settings_twoFactor_scanQr()}</p>
						<div class="flex justify-center rounded-lg border bg-white p-3">
							<img
								src={qrDataUrl}
								alt={m.settings_twoFactor_qrAlt()}
								class="h-36 w-36 sm:h-48 sm:w-48"
							/>
						</div>
					</div>

					<div class="space-y-1.5">
						<p class="text-sm text-muted-foreground">{m.settings_twoFactor_manualEntry()}</p>
						<div class="flex items-center gap-2">
							<code class="flex-1 rounded-md bg-muted px-3 py-1.5 font-mono text-sm break-all">
								{sharedKey}
							</code>
							<Button
								variant="outline"
								size="icon"
								class="size-11"
								aria-label={m.settings_twoFactor_copyKey()}
								onclick={copyKey}
							>
								{#if keyCopied}
									<Check class="h-4 w-4" />
								{:else}
									<Copy class="h-4 w-4" />
								{/if}
							</Button>
						</div>
					</div>

					<form onsubmit={verifyCode} class="space-y-3">
						<div class="flex flex-col items-center gap-2">
							<Label for={otpInputId}>{m.settings_twoFactor_verifyCode()}</Label>
							<InputOTP.Root
								inputId={otpInputId}
								class="overflow-clip [overflow-clip-margin:4px]"
								maxlength={6}
								inputmode="numeric"
								autocomplete="one-time-code"
								bind:value={code}
								onComplete={handleOtpComplete}
								disabled={isLoading}
							>
								{#snippet children({ cells })}
									<InputOTP.Group>
										{#each cells.slice(0, 3) as cell (cell)}
											<InputOTP.Slot {cell} class="max-[380px]:w-8" />
										{/each}
									</InputOTP.Group>
									<InputOTP.Separator />
									<InputOTP.Group>
										{#each cells.slice(3, 6) as cell (cell)}
											<InputOTP.Slot {cell} class="max-[380px]:w-8" />
										{/each}
									</InputOTP.Group>
								{/snippet}
							</InputOTP.Root>
						</div>
						<Button
							type="submit"
							class="h-auto min-h-11 w-full whitespace-normal"
							disabled={isLoading || cooldown.active || code.length !== 6}
						>
							{#if cooldown.active}
								{m.common_waitSeconds({ seconds: cooldown.remaining })}
							{:else if isLoading}
								<Loader2 class="me-2 h-4 w-4 animate-spin" />
								{m.settings_twoFactor_verifying()}
							{:else}
								{m.settings_twoFactor_verifySubmit()}
							{/if}
						</Button>
					</form>
				{/if}

				<Button
					variant="outline"
					class="h-auto min-h-11 w-full whitespace-normal"
					onclick={() => (open = false)}
					disabled={isVerifying}
				>
					{m.common_cancel()}
				</Button>
			</div>
		{:else}
			<RecoveryCodesPanel {recovery} onDone={() => (open = false)} />
		{/if}
	</Dialog.Content>
</Dialog.Root>
