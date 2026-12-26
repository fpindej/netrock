<script lang="ts" module>
	const SCRIPT_SRC = 'https://challenges.cloudflare.com/turnstile/v0/api.js?render=explicit';
	const LOAD_TIMEOUT_MS = 10_000;
	let loading: Promise<void> | undefined;

	// Registration and recovery share a script, even when navigation happens during its load.
	function loadScript(): Promise<void> {
		if (window.turnstile) return Promise.resolve();
		loading ??= new Promise<void>((resolve, reject) => {
			const script = document.createElement('script');
			function fail() {
				script.remove();
				reject(new Error('Failed to load Turnstile'));
			}
			script.onload = () => {
				if (window.turnstile) resolve();
				else fail();
			};
			script.onerror = fail;
			script.src = SCRIPT_SRC;
			script.async = true;
			document.head.appendChild(script);
		}).finally(() => {
			loading = undefined;
		});
		return loading;
	}
</script>

<script lang="ts">
	import { onMount } from 'svelte';
	import * as Alert from '#lib/components/ui/alert';
	import { Button } from '#lib/components/ui/button';
	import * as m from '#lib/paraglide/messages';
	import { getTurnstileSize } from './turnstile-size';

	interface Props {
		siteKey: string;
		onVerified: (token: string) => void;
		resetRef: (fn: () => void) => void;
	}

	let { siteKey, onVerified, resetRef }: Props = $props();
	let container: HTMLDivElement;
	let widgetId: string | undefined;
	let widgetSize: ReturnType<typeof getTurnstileSize> | undefined;
	let failed = $state(false);
	let generation = 0;

	function removeWidget() {
		generation++;
		if (widgetId !== undefined) window.turnstile?.remove(widgetId);
		widgetId = undefined;
	}

	function reset() {
		onVerified('');
		if (widgetId !== undefined) window.turnstile?.reset(widgetId);
	}

	async function renderWidget() {
		removeWidget();
		const attempt = generation;
		failed = false;
		onVerified('');
		function fail() {
			if (generation !== attempt) return;
			onVerified('');
			failed = true;
		}
		// A slow script can still execute. A retry must reuse the pending download.
		const timeout = setTimeout(fail, LOAD_TIMEOUT_MS);
		try {
			await loadScript();
			if (generation !== attempt) return;
			failed = false;
			if (!window.turnstile) return fail();
			widgetSize = getTurnstileSize(container.clientWidth);
			widgetId = window.turnstile.render(container, {
				sitekey: siteKey,
				size: widgetSize,
				theme: document.documentElement.classList.contains('dark') ? 'dark' : 'light',
				callback: (token: string) => {
					if (generation !== attempt) return;
					failed = false;
					onVerified(token);
				},
				'expired-callback': () => {
					if (generation === attempt) onVerified('');
				},
				'error-callback': fail
			});
		} catch {
			fail();
		} finally {
			clearTimeout(timeout);
		}
	}

	onMount(() => {
		resetRef(reset);
		void renderWidget();
		// Keep compact widgets on wider screens to preserve the verified token.
		const resizeObserver = new ResizeObserver(() => {
			if (
				widgetId !== undefined &&
				widgetSize === 'flexible' &&
				getTurnstileSize(container.clientWidth) === 'compact'
			)
				void renderWidget();
		});
		resizeObserver.observe(container);
		return () => {
			resizeObserver.disconnect();
			removeWidget();
		};
	});
</script>

<div class="w-full min-w-0 text-center" bind:this={container}></div>
{#if failed}
	<Alert.Root variant="destructive" class="flex flex-wrap items-center justify-between gap-2">
		<Alert.Description>{m.auth_captcha_error()}</Alert.Description>
		<Button type="button" variant="outline" class="min-h-11" onclick={renderWidget}>
			{m.error_tryAgain()}
		</Button>
	</Alert.Root>
{/if}
