<script lang="ts">
	import { resolve } from '$app/paths';
	import { adminRoutes, routes } from '#lib/config';
	import { getLocale } from '#lib/paraglide/runtime';
	import * as m from '#lib/paraglide/messages';
	import type { User } from '#lib/types';
	import StatTile from './StatTile.svelte';
	import { getAccountReadiness, getAccountSteps, type AccountStepKey } from './account-steps';
	import { getDashboardStats } from './stats';
	import { getFailedJobs, type DashboardResources } from './resources';

	interface Props {
		user: User;
		resources: DashboardResources;
	}

	let { user, resources }: Props = $props();

	let stats = $derived(getDashboardStats(user));
	let readiness = $derived(getAccountReadiness(user));
	let nextStep = $derived(getAccountSteps(user).find((step) => !step.done));

	const number = (value: number) => value.toLocaleString(getLocale());

	const stepLabels: Record<AccountStepKey, () => string> = {
		email: m.dashboard_step_email_title,
		twoFactor: m.dashboard_step_twoFactor_title,
		password: m.dashboard_step_password_title,
		profile: m.dashboard_step_profile_title
	};

	$effect(() => {
		if (stats.includes('users')) resources.users.ensure();
		if (stats.includes('failedJobs')) resources.jobs.ensure();
		if (stats.includes('auditLastDay')) resources.auditLastDay.ensure();
	});

	let failedJobCount = $derived(getFailedJobs(resources.jobs.data ?? []).length);
	let jobCount = $derived(resources.jobs.data?.length ?? 0);
	let signInMethods = $derived([
		...(user.hasPassword ? [m.dashboard_stat_signInMethods_password()] : []),
		...user.linkedProviders
	]);
</script>

<ul
	class="grid grid-cols-2 gap-2 sm:gap-3 lg:gap-4 xl:grid-cols-4"
	aria-label={m.dashboard_stats_label()}
>
	{#each stats as stat (stat)}
		<li class="min-w-0">
			{#if stat === 'readiness'}
				<StatTile
					label={m.dashboard_stat_readiness_label()}
					value={number(readiness.done)}
					unit={`/ ${number(readiness.total)}`}
					hint={nextStep
						? m.dashboard_stat_readiness_next({ step: stepLabels[nextStep.key]() })
						: m.dashboard_stat_readiness_done()}
					tone={nextStep ? 'attention' : 'default'}
				/>
			{:else if stat === 'users'}
				<StatTile
					label={m.dashboard_stat_users_label()}
					value={number(resources.users.data?.totalCount ?? 0)}
					hint={m.dashboard_stat_users_hint()}
					href={resolve(adminRoutes.users.path)}
					status={resources.users.status}
					onRetry={resources.users.load}
				/>
			{:else if stat === 'failedJobs'}
				<StatTile
					label={m.dashboard_stat_failedJobs_label()}
					value={number(failedJobCount)}
					hint={jobCount === 0
						? m.dashboard_stat_failedJobs_none()
						: m.dashboard_stat_failedJobs_hint({ count: jobCount })}
					href={resolve(adminRoutes.jobs.path)}
					tone={failedJobCount > 0 ? 'attention' : 'default'}
					status={resources.jobs.status}
					onRetry={resources.jobs.load}
				/>
			{:else if stat === 'auditLastDay'}
				<StatTile
					label={m.dashboard_stat_auditLastDay_label()}
					value={number(resources.auditLastDay.data?.totalCount ?? 0)}
					hint={m.dashboard_stat_auditLastDay_hint()}
					href={resolve(adminRoutes.audit.path)}
					status={resources.auditLastDay.status}
					onRetry={resources.auditLastDay.load}
				/>
			{:else if stat === 'twoFactor'}
				<StatTile
					label={m.dashboard_stat_twoFactor_label()}
					value={user.twoFactorEnabled
						? m.dashboard_stat_twoFactor_on()
						: m.dashboard_stat_twoFactor_off()}
					hint={user.twoFactorEnabled
						? m.dashboard_stat_twoFactor_onHint()
						: m.dashboard_stat_twoFactor_offHint()}
					href={resolve(routes.settings)}
				/>
			{:else if stat === 'signInMethods'}
				<StatTile
					label={m.dashboard_stat_signInMethods_label()}
					value={number(signInMethods.length)}
					hint={signInMethods.join(', ')}
					href={resolve(routes.settings)}
				/>
			{:else}
				<StatTile
					label={m.dashboard_stat_roles_label()}
					value={number(user.roles.length)}
					hint={user.roles.length > 0 ? user.roles.join(', ') : m.profile_account_noRoles()}
				/>
			{/if}
		</li>
	{/each}
</ul>
