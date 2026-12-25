<script lang="ts">
	import { Check, Circle } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages';
	import { passwordRules } from '#lib/schemas/auth.ts';

	interface Props {
		id: string;
		password: string;
	}

	let { id, password }: Props = $props();

	const rules = $derived(
		passwordRules.map((rule) => ({ label: rule.label(), met: rule.test(password) }))
	);
	const metCount = $derived(rules.filter((rule) => rule.met).length);
</script>

<!-- relative: keeps the absolutely positioned sr-only text from extending the page scroll area -->
<div class="relative text-xs text-muted-foreground">
	<div {id} class="space-y-1">
		<p>{m.auth_passwordRequirements_title()}</p>
		<ul class="grid grid-cols-1 gap-x-4 gap-y-1 sm:grid-cols-2">
			{#each rules as rule (rule.label)}
				<li class="flex items-start gap-1.5">
					{#if rule.met}
						<Check
							class="mt-0.5 size-3 shrink-0 text-success dark:text-success-foreground"
							aria-hidden="true"
						/>
					{:else}
						<Circle class="mt-0.5 size-3 shrink-0" aria-hidden="true" />
					{/if}
					<span class="min-w-0">
						{rule.label}<span class="sr-only">
							, {rule.met
								? m.auth_passwordRequirements_met()
								: m.auth_passwordRequirements_notMet()}.
						</span>
					</span>
				</li>
			{/each}
		</ul>
	</div>
	<p class="sr-only" aria-live="polite">
		{#if password}
			{m.auth_passwordRequirements_progress({ met: metCount, total: rules.length })}
		{/if}
	</p>
</div>
