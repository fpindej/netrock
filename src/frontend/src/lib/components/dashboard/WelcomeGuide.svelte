<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import { Sparkles, UserPen, Shield, ShieldCheck } from '@lucide/svelte';
	import { getAdminSections } from '#lib/config/index.ts';
	import * as m from '#lib/paraglide/messages.js';
	import type { User } from '#lib/types/index.ts';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();

	// The admin tip describes the Administration section, so it shows only to users who may open it.
	let hasAdministration = $derived(
		getAdminSections(user).some((section) => section.scope === 'Tenant')
	);
</script>

<Card.Root class="border-primary/20 bg-gradient-to-r from-primary/5 to-transparent">
	<Card.Header>
		<Card.Title class="flex items-center gap-2">
			<Sparkles class="size-5 text-primary" />
			{m.dashboard_guide_title()}
		</Card.Title>
		<Card.Description>
			{m.dashboard_guide_description()}
		</Card.Description>
	</Card.Header>
	<Card.Content>
		<div class="grid gap-4 text-sm sm:grid-cols-2" class:lg:grid-cols-3={hasAdministration}>
			<div class="flex items-start gap-3">
				<UserPen class="mt-0.5 size-4 shrink-0 text-primary" />
				<span class="text-muted-foreground">{m.dashboard_guide_profile()}</span>
			</div>
			<div class="flex items-start gap-3">
				<Shield class="mt-0.5 size-4 shrink-0 text-primary" />
				<span class="text-muted-foreground">{m.dashboard_guide_security()}</span>
			</div>
			{#if hasAdministration}
				<div class="flex items-start gap-3">
					<ShieldCheck class="mt-0.5 size-4 shrink-0 text-primary" />
					<span class="text-muted-foreground">{m.dashboard_guide_admin()}</span>
				</div>
			{/if}
		</div>
	</Card.Content>
</Card.Root>
