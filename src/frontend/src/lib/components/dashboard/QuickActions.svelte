<script lang="ts">
	import * as Card from '#lib/components/ui/card/index.ts';
	import { resolve } from '$app/paths';
	import { routes, adminRoutes, getAdminSectionLanding } from '#lib/config/index.ts';
	import { UserPen, Settings, ShieldCheck, ServerCog, ArrowUpRight } from '@lucide/svelte';
	import * as m from '#lib/paraglide/messages.js';
	import type { User } from '#lib/types/index.ts';

	interface Props {
		user: User | null | undefined;
	}

	let { user }: Props = $props();

	// The admin and platform cards each describe a whole sidebar section, so each links to the
	// first page there the user may open and is hidden when they may open none.
	let administrationPage = $derived(getAdminSectionLanding(user, 'Tenant'));
	let platformPage = $derived(getAdminSectionLanding(user, 'Platform'));

	// Profile and Settings always show; three cards fit one row on large screens, four go 2x2
	// there and share one row only on extra-large screens.
	let cardCount = $derived(
		2 + Number(administrationPage !== undefined) + Number(platformPage !== undefined)
	);
</script>

<section>
	<h4 class="mb-4 text-sm font-medium text-muted-foreground">
		{m.dashboard_quickActions()}
	</h4>
	<div
		class="grid gap-4 sm:grid-cols-2"
		class:lg:grid-cols-3={cardCount === 3}
		class:xl:grid-cols-4={cardCount === 4}
	>
		<a href={resolve(routes.profile)} class="group block min-h-11 text-foreground">
			<Card.Root class="card-hover h-full hover:border-primary/50">
				<Card.Header>
					<div class="flex items-center justify-between">
						<div
							class="flex size-10 items-center justify-center rounded-lg bg-primary/10 text-primary"
						>
							<UserPen class="size-5" />
						</div>
						<ArrowUpRight
							class="size-4 text-muted-foreground opacity-0 transition-opacity group-hover:opacity-100"
						/>
					</div>
					<Card.Title class="text-base">{m.nav_profile()}</Card.Title>
					<Card.Description>{m.dashboard_quickAction_profile()}</Card.Description>
				</Card.Header>
			</Card.Root>
		</a>

		<a href={resolve(routes.settings)} class="group block min-h-11 text-foreground">
			<Card.Root class="card-hover h-full hover:border-primary/50">
				<Card.Header>
					<div class="flex items-center justify-between">
						<div
							class="flex size-10 items-center justify-center rounded-lg bg-primary/10 text-primary"
						>
							<Settings class="size-5" />
						</div>
						<ArrowUpRight
							class="size-4 text-muted-foreground opacity-0 transition-opacity group-hover:opacity-100"
						/>
					</div>
					<Card.Title class="text-base">{m.nav_settings()}</Card.Title>
					<Card.Description>{m.dashboard_quickAction_settings()}</Card.Description>
				</Card.Header>
			</Card.Root>
		</a>

		{#if administrationPage}
			<a
				href={resolve(adminRoutes[administrationPage].path)}
				class="group block min-h-11 text-foreground"
			>
				<Card.Root class="card-hover h-full hover:border-primary/50">
					<Card.Header>
						<div class="flex items-center justify-between">
							<div
								class="flex size-10 items-center justify-center rounded-lg bg-primary/10 text-primary"
							>
								<ShieldCheck class="size-5" />
							</div>
							<ArrowUpRight
								class="size-4 text-muted-foreground opacity-0 transition-opacity group-hover:opacity-100"
							/>
						</div>
						<Card.Title class="text-base">{m.nav_admin()}</Card.Title>
						<Card.Description>{m.dashboard_quickAction_admin()}</Card.Description>
					</Card.Header>
				</Card.Root>
			</a>
		{/if}

		{#if platformPage}
			<a
				href={resolve(adminRoutes[platformPage].path)}
				class="group block min-h-11 text-foreground"
			>
				<Card.Root class="card-hover h-full hover:border-primary/50">
					<Card.Header>
						<div class="flex items-center justify-between">
							<div
								class="flex size-10 items-center justify-center rounded-lg bg-primary/10 text-primary"
							>
								<ServerCog class="size-5" />
							</div>
							<ArrowUpRight
								class="size-4 text-muted-foreground opacity-0 transition-opacity group-hover:opacity-100"
							/>
						</div>
						<Card.Title class="text-base">{m.nav_platform()}</Card.Title>
						<Card.Description>{m.dashboard_quickAction_platform()}</Card.Description>
					</Card.Header>
				</Card.Root>
			</a>
		{/if}
	</div>
</section>
