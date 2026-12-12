<script lang="ts">
	import * as Card from '$lib/components/ui/card';
	import { ArrowUp, KeyRound, Shield, Users } from '@lucide/svelte';
	import type { AdminRole } from '$lib/types';
	import { cn, formatBuiltInRoleRanks, getHighestCustomRank } from '$lib/utils';
	import * as m from '$lib/paraglide/messages';

	interface Props {
		/** The roles list, for the built-in ranks in the footer. */
		roles: AdminRole[];
		/** The exclusive upper bound of a custom role's rank, or null when it is not known. */
		tenantRankCeiling: number | null | undefined;
		class?: string;
	}

	let { roles, tenantRankCeiling, class: className }: Props = $props();

	let highestCustomRank = $derived(getHighestCustomRank(tenantRankCeiling));
	let builtInRanks = $derived(formatBuiltInRoleRanks(roles));
	let rules = $derived([
		{ icon: Users, text: m.admin_roles_ruleUserRank() },
		{ icon: ArrowUp, text: m.admin_roles_ruleStrictlyHigher() },
		{ icon: KeyRound, text: m.admin_roles_ruleHoldPermissions() },
		{
			icon: Shield,
			text:
				highestCustomRank === null
					? m.admin_roles_rulePlatformNoCeiling()
					: m.admin_roles_rulePlatform({ max: highestCustomRank })
		}
	]);
</script>

<Card.Root class={cn('self-start', className)}>
	<Card.Header class="pb-3">
		<h4 class="font-semibold">{m.admin_roles_howRanksWork()}</h4>
	</Card.Header>
	<Card.Content class="space-y-4">
		<ul class="space-y-3 text-sm">
			{#each rules as rule (rule.text)}
				<li class="flex items-start gap-3">
					<rule.icon class="mt-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
					<span class="min-w-0 break-words">{rule.text}</span>
				</li>
			{/each}
		</ul>
		{#if builtInRanks}
			<p class="border-t pt-3 text-xs text-muted-foreground">
				{m.admin_roles_builtInRanks({ roles: builtInRanks })}
			</p>
		{/if}
	</Card.Content>
</Card.Root>
