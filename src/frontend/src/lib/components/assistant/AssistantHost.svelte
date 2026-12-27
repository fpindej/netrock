<script lang="ts">
	import { tick, type Snippet } from 'svelte';
	import { MediaQuery } from 'svelte/reactivity';
	import { afterNavigate, goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page } from '$app/state';
	import { routes } from '#lib/config';
	import type { User, AssistantStatus } from '#lib/types';
	import { hasPermission, Permissions } from '#lib/utils/permissions.ts';
	import { focusPage } from '#lib/utils/navigation-focus.ts';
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
		shell: Snippet<[Snippet]>;
	}
	let { user, available, shell, status, tenantId, workspaceLabel }: Props = $props();
	const phone = new MediaQuery('(max-width: 47.999rem)');
	let id = $derived(user.id);
	let allowed = $derived(
		available &&
			(tenantId ? !!status?.membershipId : hasPermission(user, Permissions.Assistant.Use))
	);
	let policy = $derived(status ? assistantPolicy(status) : undefined);
	let access = $derived(new AssistantAccess(id, allowed, policy, tenantId));
	let expanded = $derived(
		page.route.id === '/(app)/assistant' || page.route.id === '/(app)/t/[tenantId]/assistant'
	);
	let modal = $derived(phone.current && !expanded);
	let tab = $state<AssistantAccess>();
	let dialog = $state<HTMLDialogElement>();
	let opened = $state<AssistantAccess>();
	// Navigation within the authenticated layout keeps the same instance. A new identity
	// or a revoked grant destroys the composer, its request and all in-memory history.
	let visible = $derived(access.available && (opened === access || expanded));
	let opener: HTMLElement | null = null;
	let previous = $state<string>();
	let returnTo: URL | undefined;
	let current = $derived(page.route.id);
	let source = $derived(expanded ? previous : current);
	let context = $derived.by(() => {
		switch (source) {
			case '/(app)/dashboard':
				return {
					routeLabel: m.nav_dashboard(),
					suggestions: [
						m.assistant_help_suggestion_sessions(),
						m.assistant_help_suggestion_activity()
					]
				};
			case '/(app)/profile':
				return {
					routeLabel: m.nav_profile(),
					suggestions: [
						m.assistant_help_suggestion_profile(),
						m.assistant_help_suggestion_password()
					]
				};
			case '/(app)/settings':
				return { routeLabel: m.nav_settings() };
			default:
				return {};
		}
	});

	function focusComposer() {
		const input = dialog?.querySelector<HTMLElement>('textarea:enabled, button[data-stop]');
		input?.focus({ preventScroll: true });
		const pane = input?.closest('section');
		if (pane) pane.scrollTop = pane.scrollHeight;
	}

	async function show() {
		const gate = access;
		const trigger = document.activeElement;
		if (!(await gate.verify()) || gate !== access) return;
		if (trigger instanceof HTMLElement) opener = trigger;
		opened = gate;
		await tick();
		focusComposer();
	}

	provideAssistant({
		get available() {
			return access.available;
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
		const gate = access;
		if (!(await gate.verify()) || gate !== access || !visible) return;
		await goto(tenantId ? resolve(`t/${tenantId}/assistant`) : resolve(routes.assistant));
	}

	// Expansion, sidebar links and browser history all enter the same workspace tab.
	afterNavigate(({ from }) => {
		if (!expanded || !access.available || from?.route.id === current) return;
		const origin =
			from?.route.id?.startsWith('/(app)/') && from.params?.tenantId === tenantId
				? from
				: undefined;
		previous = origin?.route.id ?? undefined;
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
		if (!(await gate.verify()) || gate !== access) return 'unknown';
		opened = undefined;
		opener = null;
		previous = undefined;
		returnTo = undefined;
		await goto(resolve(target));
		focusPage();
		return 'opened';
	}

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
		previous = undefined;
		returnTo = undefined;
	}

	$effect(() => {
		const gate = access;
		return () => {
			gate.deny();
			tab = undefined;
			opened = undefined;
			opener = null;
			previous = undefined;
			returnTo = undefined;
		};
	});

	$effect(() => {
		if (!access.available) {
			if (opened || expanded) void tick().then(focusPage);
			opened = undefined;
			previous = undefined;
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
				candidate = new AssistantAccess(id, allowed, policy, tenantId);
				await candidate.verify();
				if (access === failed && !candidate.retryable) access = candidate;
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
		const check = () => void gate.verify();
		const timer = setInterval(check, visible ? 5000 : 30000);
		window.addEventListener('focus', check);
		const offline = () => gate.deny(true);
		window.addEventListener('offline', offline);
		return () => {
			clearInterval(timer);
			window.removeEventListener('focus', check);
			window.removeEventListener('offline', offline);
		};
	});

	$effect(() => {
		if (!expanded || !access.available) return;
		// Browser Back or a sidebar link must leave the page without reopening the overlay.
		opened = undefined;
		tab = access;
		void access.verify();
	});

	$effect(() => {
		const panel = dialog;
		if (!panel || !visible) return;
		if (modal) panel.showModal();
		else panel.show();
		focusComposer();
		return () => panel.close();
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
{@render shell(panel)}

{#snippet panel()}
	{#if access.available}
		{#key access}
			<dialog
				bind:this={dialog}
				aria-labelledby="assistant-help-title"
				oncancel={(event) => {
					event.preventDefault();
					void close();
				}}
				class="[container-type:size] max-h-none overflow-hidden bg-card text-card-foreground {expanded
					? 'static mx-auto my-0 min-h-0 w-full max-w-5xl flex-1 rounded-2xl border p-3 shadow-card sm:p-5 lg:px-8 lg:py-6'
					: 'fixed inset-0 z-40 m-0 h-dvh w-full max-w-none p-4 pt-[max(1rem,env(safe-area-inset-top,0px))] pb-[max(1rem,env(safe-area-inset-bottom,0px))] shadow-2xl md:inset-auto md:end-6 md:bottom-6 md:h-[min(40rem,calc(100dvh-3rem))] md:w-[25rem] md:rounded-2xl md:border md:p-5'}"
			>
				<AssistantHelp
					{status}
					{visible}
					usedToday={access.usedToday}
					sharedLimitReached={access.sharedLimitReached}
					userLimit={access.userLimit}
					workspace={tenantId && status?.membershipId
						? { tenantId, expectedMembershipId: status.membershipId }
						: undefined}
					{workspaceLabel}
					{navigate}
					{...context}
					onClose={close}
					onExpand={expanded ? undefined : expand}
					verify={access.verify}
					onDenied={access.deny}
				/>
			</dialog>
		{/key}
	{/if}
{/snippet}
