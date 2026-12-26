<script lang="ts">
	import * as Tooltip from '#lib/components/ui/tooltip';
	import LoginForm from '../LoginForm.svelte';
	import ResetPasswordForm from '../ResetPasswordForm.svelte';
	import ForgotPasswordForm from '../ForgotPasswordForm.svelte';
	import VerifyEmail from '../../../../routes/(public)/verify-email/+page.svelte';
	import Callback from '../../../../routes/(public)/oauth/callback/+page.svelte';
	import type { User } from '#lib/types';

	interface Props {
		screen?: 'login' | 'reset' | 'forgot' | 'verify' | 'callback';
		invited?: boolean;
		token?: string;
		user?: User;
	}
	let { screen = 'login', invited = false, token = '', user }: Props = $props();
	const layout = $derived({
		user: user ?? null,
		backendError: null,
		hadSession: !!user,
		locale: 'en' as const,
		apiUrl: undefined,
		turnstileSiteKey: 'test'
	});
</script>

<Tooltip.Provider>
	{#if screen === 'reset'}
		<ResetPasswordForm {token} {invited} {user} />
	{:else if screen === 'forgot'}
		<ForgotPasswordForm turnstileSiteKey="test" />
	{:else if screen === 'verify'}
		<VerifyEmail data={{ ...layout, token }} />
	{:else if screen === 'callback'}
		<Callback data={{ ...layout, error: 'provider_denied' }} />
	{:else}
		<LoginForm />
	{/if}
</Tooltip.Provider>
