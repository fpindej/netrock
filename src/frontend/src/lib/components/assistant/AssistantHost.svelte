<script lang="ts">
	import { tick, untrack, type Snippet } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { afterNavigate, goto, refreshAll } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page } from '$app/state';
	import { Sparkles } from '@lucide/svelte';
	import { Button } from '#lib/components/ui/button';
	import { routes } from '#lib/config';
	import type { User, AssistantStatus, WorkspaceAccess, WorkspaceDestination } from '#lib/types';

	import { focusPage, MAIN_CONTENT_ID } from '#lib/utils/navigation-focus.ts';
	import { AssistantAccess, assistantPolicy } from '#lib/state/assistant.svelte.ts';
	import * as m from '#lib/paraglide/messages';
	import { navigationTarget } from './navigation';
	import AssistantHelp from './AssistantHelp.svelte';
	import { provideAssistant } from './context';

	interface Props {
		user: User;
		available: boolean;
		status?: AssistantStatus;
		tenantId?: string;
		workspaceLabel?: string;
		destinations?: WorkspaceDestination[] | null;
		navigation?: WorkspaceAccess;
		excluded?: string;
		shell: Snippet<[Snippet, Snippet]>;
	}
	let {
		user,
		available,
		shell,
		status: pageStatus,
		tenantId: routeTenant,
		workspaceLabel: pageLabel,
		destinations,
		navigation,
		excluded
	}: Props = $props();
	const phone = new MediaQuery('(max-width: 47.999rem)');
	const id = $derived(user.id);
	// A tab preference can veto a mismatch, but cannot create or replace a chat.
	interface Session {
		userId: string;
		tenantId: string;
		status: AssistantStatus;
		label?: string;
	}
	let retained = $state.raw<Session>();
	const account = $derived(
		!page.params.tenantId &&
			!page.error &&
			(page.route.id === '/(app)/settings' ||
				page.route.id === '/(app)/profile' ||
				page.route.id === '/(app)/dashboard')
	);
	const session = $derived.by(() => {
		if (
			routeTenant &&
			page.params.tenantId === routeTenant &&
			available &&
			pageStatus?.isAvailable &&
			pageStatus.membershipId &&
			!page.error
		)
			return { userId: id, tenantId: routeTenant, status: pageStatus, label: pageLabel };
		if (
			!account ||
			!retained ||
			retained.userId !== id ||
			excluded === retained.tenantId ||
			!destinations?.some((entry) => entry.tenantId === retained?.tenantId)
		)
			return;
		if (
			navigation &&
			(navigation.tenantId !== retained.tenantId ||
				navigation.membershipId !== retained.status.membershipId ||
				!navigation.permissions.includes('assistant.use'))
		)
			return;
		return retained;
	});
	const tenantId = $derived(session?.tenantId);
	const status = $derived(session?.status);
	const membershipId = $derived(status?.membershipId);
	const allowed = $derived(!!session);
	const policy = $derived(status ? assistantPolicy(status) : undefined);
	let access = $derived(new AssistantAccess(id, allowed, policy, tenantId, membershipId));
	let expanded = $derived(page.route.id === '/(app)/t/[tenantId]/assistant');
	let modal = $derived(phone.current && !expanded);
	let tab = $state<AssistantAccess>();
	let dialog = $state<HTMLDialogElement>();
	// Hide before paint on every transition. Only that visit's verification may reveal
	// the still-mounted transcript. An older response cannot reopen a closed panel.
	const path = $derived(page.url.pathname + page.url.search);
	const visit = $derived({ path, account, access });
	let verified = $state.raw<typeof visit>();
	let opened = $state<AssistantAccess>();
	let focused = $state.raw<typeof visit>();
	const ready = $derived(access.available && verified === visit);
	let collapsed = $state<AssistantAccess>();
	let resumeButton = $state<HTMLButtonElement | null>(null);
	const minimized = $derived(
		ready &&
			!expanded &&
			opened === access &&
			(collapsed === access || (modal && focused !== visit))
	);
	const visible = $derived(ready && !minimized && (opened === access || expanded));
	$effect.pre(() => {
		const next = visit;
		if (
			!next.access.available ||
			(!expanded && !account && untrack(() => verified?.access) !== next.access)
		)
			return;
		void next.access.verify().then((ok) => {
			if (ok && visit === next) verified = next;
		});
	});
	let opener: HTMLElement | null = null;

	let returnTo: URL | undefined;
	let current = $derived(page.route.id);
	function focusComposer() {
		const input = dialog?.querySelector<HTMLElement>('textarea:enabled, button[data-stop]');
		input?.focus({ preventScroll: true });
		const pane = input?.closest('[data-chat-body]');
		if (pane) pane.scrollTop = pane.scrollHeight;
	}

	async function show() {
		const next = visit;
		const trigger = document.activeElement;
		if (!(await next.access.verify()) || next !== visit) return;
		if (trigger instanceof HTMLElement) opener = trigger;
		retained = session;
		verified = next;
		opened = next.access;
		collapsed = undefined;
		focused = next;
		await tick();
		focusComposer();
	}

	provideAssistant({
		get available() {
			return account ? ready : access.available;
		},
		get tenantId() {
			return ready ? tenantId : undefined;
		},
		get tabOpen() {
			return expanded || tab === access;
		},
		get open() {
			return visible;
		},
		show
	});

	async function expand() {
		const source = visit;
		if (!(await source.access.verify()) || source !== visit || !visible) return;
		if (tenantId) await goto(resolve(`t/${tenantId}/assistant`));
	}

	// Expansion, sidebar links and browser history all enter the same workspace tab.
	afterNavigate(({ from, type }) => {
		if (
			!expanded &&
			from?.route.id === '/(app)/t/[tenantId]/assistant' &&
			tab === access &&
			type !== 'popstate' &&
			account
		) {
			// A deliberate destination leaves room for the page. Back and explicit close
			// leave the tab without spawning an overlay.
			opened = access;
			tab = undefined;
		}
		if (!expanded || !access.available || from?.route.id === current) return;
		const origin =
			from?.route.id?.startsWith('/(app)/') &&
			(from.params?.tenantId === tenantId ||
				(!from.params?.tenantId && retained?.tenantId === tenantId))
				? from
				: undefined;

		returnTo = origin?.url;
		opener = null;
		// The root layout first focuses the page heading on navigation.
		void tick().then(focusComposer);
	});

	async function navigate(question: string) {
		const target = navigationTarget(question, user);
		if (target === undefined) return 'question';
		if (!target) return 'unknown';
		const gate = access;
		const source = visit;
		if (!(await gate.verify()) || source !== visit || !visible) return 'unknown';
		opened = gate;
		opener = null;

		returnTo = undefined;
		await goto(resolve(target));
		focusPage();
		return 'opened';
	}

	async function minimize() {
		collapsed = access;
		await tick();
		resumeButton?.focus({ preventScroll: true });
	}

	// Check once after the browser scrolls a newly focused control into view.
	// Ordinary scrolling should never collapse a conversation.
	$effect(() => {
		const panel = dialog;
		if (!visible || !panel || expanded || modal) return;
		const main = document.getElementById(MAIN_CONTENT_ID);
		if (!main) return;
		let frame = 0;
		const revealFocus = (event: FocusEvent) => {
			cancelAnimationFrame(frame);
			const target = event.target;
			if (!(target instanceof HTMLElement) || target.tabIndex < 0 || panel.contains(target)) return;
			frame = requestAnimationFrame(() => {
				if (!panel.open || document.activeElement !== target || !target.matches(':focus-visible'))
					return;
				const field = target.getBoundingClientRect();
				const chat = panel.getBoundingClientRect();
				if (
					field.left < chat.right &&
					field.right > chat.left &&
					field.top < chat.bottom &&
					field.bottom > chat.top
				) {
					collapsed = access;
					void tick().then(() => {
						if (document.activeElement === target) target.scrollIntoView({ block: 'nearest' });
					});
				}
			});
		};
		main.addEventListener('focusin', revealFocus);
		return () => {
			cancelAnimationFrame(frame);
			main.removeEventListener('focusin', revealFocus);
		};
	});

	async function close() {
		opened = undefined;
		if (expanded) {
			tab = undefined;
			// eslint-disable-next-line svelte/no-navigation-without-resolve -- returnTo is the resolved app URL supplied by SvelteKit
			await goto(returnTo ?? (tenantId ? resolve(`t/${tenantId}`) : resolve(routes.dashboard)), {
				replace: true
			});
		}
		await tick();
		if (opener?.isConnected) opener.focus();
		else focusPage();
		opener = null;

		returnTo = undefined;
	}

	$effect(() => {
		const gate = access;
		return () => {
			gate.deny();
			retained = undefined;
			verified = undefined;
			focused = undefined;
			collapsed = undefined;
			tab = undefined;
			opened = undefined;
			opener = null;

			returnTo = undefined;
		};
	});

	// Only an explicit workspace route can establish a fresh grant. Run
	// once per policy change, independently of closing or leaving the panel.
	$effect(() => {
		if (access.policyChanged && untrack(() => routeTenant && !account)) void refreshAll();
	});

	$effect(() => {
		if (!access.available) {
			if (opened || expanded) void tick().then(focusPage);
			// A temporary outage still destroys the transcript. A subsequent account-page
			// visit can only start a fresh chat from an explicit workspace route.
			retained = undefined;
			opened = undefined;

			returnTo = undefined;
			opener = null;
			if (expanded)
				void goto(tenantId ? resolve(`t/${tenantId}`) : resolve(routes.dashboard), {
					replace: true
				});
			if (!access.retryable || !allowed) return;
			const failed = access;
			let candidate: AssistantAccess | undefined;
			const retry = async () => {
				if (candidate || !navigator.onLine) return;
				candidate = new AssistantAccess(id, allowed, policy, tenantId, membershipId);
				await candidate.verify();
				if (access === failed && !candidate.retryable) {
					access = candidate;
				}
				candidate = undefined;
			};
			window.addEventListener('online', retry);
			window.addEventListener('focus', retry);
			const timer = setInterval(retry, 30000);
			return () => {
				candidate?.deny();
				clearInterval(timer);
				window.removeEventListener('online', retry);
				window.removeEventListener('focus', retry);
			};
		}
		const gate = access;
		let checking = false;
		const check = async () => {
			if (checking) return;
			checking = true;
			await gate.verify();
			checking = false;
		};
		const timer = setInterval(check, visible || minimized ? 5000 : 30000);
		window.addEventListener('focus', check);
		const resume = () => {
			if (!document.hidden) void check();
		};
		document.addEventListener('visibilitychange', resume);
		const offline = () => gate.deny(true);
		window.addEventListener('offline', offline);
		return () => {
			clearInterval(timer);
			window.removeEventListener('focus', check);
			document.removeEventListener('visibilitychange', resume);
			window.removeEventListener('offline', offline);
		};
	});

	$effect(() => {
		if (!expanded || !access.available) return;
		// Browser Back or a sidebar link must leave the page without reopening the overlay.
		opened = undefined;
		collapsed = undefined;
		tab = access;
		retained = session;
	});

	$effect(() => {
		const panel = dialog;
		if (!panel || !visible) return;
		const previous = document.activeElement;
		if (modal) panel.showModal();
		else panel.show();
		if (expanded || focused === visit) focusComposer();
		else if (previous instanceof HTMLElement && previous !== document.body && previous.isConnected)
			previous.focus({ preventScroll: true });
		else focusPage();
		return () => panel.close();
	});

	// Mobile browsers can shrink only the visual viewport for the software keyboard.
	// Keep the composer within that viewport and leave the page scroll position alone.
	$effect(() => {
		const panel = dialog;
		const viewport = window.visualViewport;
		if (!panel || !visible || !phone.current || !viewport) return;
		const fit = () => {
			if (viewport.scale !== 1) return;
			const top = panel.getBoundingClientRect().top;
			panel.style.maxHeight = Math.max(0, viewport.height + viewport.offsetTop - top) + 'px';
			const pane = panel.querySelector('[data-chat-body]');
			if (pane && panel.querySelector('textarea:focus')) pane.scrollTop = pane.scrollHeight;
		};
		fit();
		viewport.addEventListener('resize', fit);
		viewport.addEventListener('scroll', fit);
		return () => {
			viewport.removeEventListener('resize', fit);
			viewport.removeEventListener('scroll', fit);
			panel.style.removeProperty('max-height');
		};
	});

	function escape(event: KeyboardEvent) {
		if (
			event.key === 'Escape' &&
			!event.defaultPrevented &&
			!event.isComposing &&
			visible &&
			dialog?.contains(document.activeElement)
		) {
			event.preventDefault();
			void close();
		}
	}
</script>

<svelte:window onkeydown={escape} />
{@render shell(panel, resume)}

{#snippet resume()}
	{#if minimized}
		<div
			class="flex shrink-0 items-center justify-between gap-3 border-t bg-card px-4 pt-2 pb-[max(0.5rem,env(safe-area-inset-bottom,0px))]"
		>
			<bdi class="min-w-0 truncate text-sm font-medium" title={session?.label}>
				{session?.label}
			</bdi>
			<Button
				bind:ref={resumeButton}
				class="min-h-11 shrink-0 rounded-full px-4"
				onclick={show}
				aria-haspopup="dialog"
			>
				<Sparkles aria-hidden="true" />{m.assistant_resume()}
			</Button>
		</div>
	{/if}
{/snippet}

{#snippet panel()}
	{#if access.available && tenantId && status?.membershipId}
		{#key access}
			<dialog
				bind:this={dialog}
				aria-labelledby="assistant-help-title"
				oncancel={(event) => {
					event.preventDefault();
					void close();
				}}
				class="[container-type:size] max-h-none overflow-clip bg-card text-card-foreground {expanded
					? 'static mx-auto my-0 min-h-0 w-full max-w-5xl flex-1 rounded-2xl border p-3 shadow-card sm:p-5 lg:px-8 lg:py-6'
					: 'fixed inset-0 z-40 m-0 h-dvh w-full max-w-none p-4 pt-[max(1rem,env(safe-area-inset-top,0px))] pb-[max(1rem,env(safe-area-inset-bottom,0px))] shadow-2xl md:inset-auto md:end-6 md:bottom-6 md:h-[min(40rem,calc(100dvh-3rem))] md:w-[25rem] md:rounded-2xl md:border md:p-5 motion-safe:md:animate-rise'}"
			>
				<AssistantHelp
					status={access.status ?? status}
					{visible}
					{expanded}
					workspace={{ tenantId, expectedMembershipId: status.membershipId }}
					workspaceLabel={session?.label}
					{navigate}
					routeLabel={account ? undefined : m.workspace_singular()}
					onClose={close}
					onMinimize={expanded || modal ? undefined : minimize}
					onExpand={expanded ? undefined : expand}
					verify={access.verify}
					onDenied={access.deny}
				/>
			</dialog>
		{/key}
	{/if}
{/snippet}
