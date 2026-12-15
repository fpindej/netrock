<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Anchor, ArrowUp, Equal, KeyRound, Shield, Users } from '@lucide/svelte';
	import { cn } from '#lib/utils/index.ts';
	import * as m from '#lib/paraglide/messages.js';

	interface Props {
		class?: string;
	}

	let { class: className }: Props = $props();

	const rules = [
		{ icon: Users, text: m.admin_roles_ruleUserLevel() },
		{ icon: ArrowUp, text: m.admin_roles_ruleStrictlyHigher() },
		{ icon: Equal, text: m.admin_roles_ruleSameLevel() },
		{ icon: KeyRound, text: m.admin_roles_ruleHoldPermissions() },
		{ icon: Anchor, text: m.admin_roles_ruleFixedLevels() },
		{ icon: Shield, text: m.admin_roles_rulePlatform() }
	];
</script>

<Card.Root class={cn('self-start', className)}>
	<Card.Header class="pb-3">
		<h4 class="font-semibold">{m.admin_roles_howRanksWork()}</h4>
	</Card.Header>
	<Card.Content>
		<ul class="space-y-3 text-sm">
			{#each rules as rule (rule.text)}
				<li class="flex items-start gap-3">
					<rule.icon class="mt-0.5 size-4 shrink-0 text-muted-foreground" aria-hidden="true" />
					<span class="min-w-0 break-words">{rule.text}</span>
				</li>
			{/each}
		</ul>
	</Card.Content>
</Card.Root>
