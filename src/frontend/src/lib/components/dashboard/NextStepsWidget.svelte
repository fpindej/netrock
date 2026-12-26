<script lang="ts">
	import { resolve } from '$app/paths';
	import { routes } from '#lib/config';
	import { CircleCheck, CircleDashed, ShieldCheck } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import DashboardWidget from './DashboardWidget.svelte';
	import { getAccountSteps, type AccountStepKey } from './account-steps';
	import type { DashboardWidgetProps } from './widgets';

	let { user }: DashboardWidgetProps = $props();

	let steps = $derived(getAccountSteps(user));
	let allDone = $derived(steps.every((step) => step.done));

	interface StepCopy {
		title: () => string;
		pending: () => string;
		done: () => string;
		/** The page that completes the step; none when the step is done elsewhere (email link). */
		action?: { label: () => string; href: () => string };
	}

	const copy: Record<AccountStepKey, StepCopy> = {
		email: {
			title: m.dashboard_step_email_title,
			pending: m.dashboard_step_email_pending,
			done: m.dashboard_step_email_done
		},
		twoFactor: {
			title: m.dashboard_step_twoFactor_title,
			pending: m.dashboard_step_twoFactor_pending,
			done: m.dashboard_step_twoFactor_done,
			action: { label: m.dashboard_step_twoFactor_action, href: () => resolve(routes.settings) }
		},
		password: {
			title: m.dashboard_step_password_title,
			pending: m.dashboard_step_password_pending,
			done: m.dashboard_step_password_done,
			action: { label: m.dashboard_step_password_action, href: () => resolve(routes.settings) }
		},
		profile: {
			title: m.dashboard_step_profile_title,
			pending: m.dashboard_step_profile_pending,
			done: m.dashboard_step_profile_done,
			action: { label: m.dashboard_step_profile_action, href: () => resolve(routes.profile) }
		}
	};
</script>

<DashboardWidget title={m.dashboard_nextSteps_title()}>
	{#if allDone}
		<div class="mb-3 flex items-start gap-3 rounded-lg bg-muted/40 p-3">
			<ShieldCheck aria-hidden="true" class="mt-0.5 size-5 shrink-0 text-success" />
			<p class="min-w-0 text-sm">{m.dashboard_nextSteps_allDone()}</p>
		</div>
	{/if}
	<ul class="divide-y">
		{#each steps as step (step.key)}
			{@const text = copy[step.key]}
			<li class="flex flex-col gap-2 py-3 first:pt-0 last:pb-0 sm:flex-row sm:items-center">
				<div class="flex min-w-0 flex-1 items-start gap-3">
					{#if step.done}
						<CircleCheck aria-hidden="true" class="mt-0.5 size-4 shrink-0 text-success" />
					{:else}
						<CircleDashed aria-hidden="true" class="mt-0.5 size-4 shrink-0 text-primary" />
					{/if}
					<div class="min-w-0">
						<p class="text-sm font-medium">
							{text.title()}
							<span class="sr-only">
								{step.done ? m.dashboard_step_doneLabel() : m.dashboard_step_pendingLabel()}
							</span>
						</p>
						<p class="text-xs text-muted-foreground">
							{step.done ? text.done() : text.pending()}
						</p>
					</div>
				</div>
				{#if !step.done && text.action}
					<!-- eslint-disable svelte/no-navigation-without-resolve -- href is pre-resolved -->
					<a
						href={text.action.href()}
						class="inline-flex min-h-11 w-full shrink-0 items-center justify-center rounded-md border bg-background px-4 text-sm font-medium hover:bg-accent hover:text-accent-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none sm:w-auto"
					>
						{text.action.label()}
					</a>
					<!-- eslint-enable svelte/no-navigation-without-resolve -->
				{/if}
			</li>
		{/each}
	</ul>
</DashboardWidget>
