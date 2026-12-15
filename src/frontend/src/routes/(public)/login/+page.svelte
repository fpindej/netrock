<script lang="ts">
	import { onMount, tick } from 'svelte';
	import { goto } from '$app/navigation';
	import { resolve } from '$app/paths';
	import { page } from '$app/state';
	import { routes } from '#lib/config/index.ts';
	import { LoginForm } from '#lib/components/auth/index.ts';
	import { toast } from '#lib/components/ui/sonner/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	let { data } = $props();

	// Set by the register form through `goToLoginWithEmail`; read once, client-side only.
	const prefillEmail = page.state.loginEmail;

	onMount(async () => {
		if (data.reason) {
			// Defer one tick so the Toaster portal (rendered in the root layout)
			// is fully initialised after hydration. Without this, toasts fired
			// during the very first mount cycle of a hard navigation are lost.
			await tick();

			if (data.reason === 'session_expired') {
				toast.error(m.auth_sessionExpired_title(), {
					description: m.auth_sessionExpired_description()
				});
			} else if (data.reason === 'password_changed') {
				toast.success(m.auth_passwordChanged_title(), {
					description: m.auth_passwordChanged_description()
				});
			}
		}

		// Clean the URL so bookmarking or refreshing won't re-show toasts, and clear the history
		// state so going back to this entry does not keep the email around
		if (data.reason || prefillEmail) {
			goto(resolve(routes.login), { shallow: true, replace: true }).catch(() => {});
		}
	});
</script>

<svelte:head>
	<title>{m.meta_titleTemplate({ title: m.meta_login_title() })}</title>
	<meta name="description" content={m.meta_login_description()} />
</svelte:head>

<LoginForm apiUrl={data.apiUrl} {prefillEmail} />
