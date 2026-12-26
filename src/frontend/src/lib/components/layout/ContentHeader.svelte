<script lang="ts">
	import * as Breadcrumb from '#lib/components/ui/breadcrumb';
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { breadcrumbState } from '#lib/state/breadcrumb.svelte.ts';
	import { adminRoutes, routes } from '#lib/config';
	import * as m from '#lib/paraglide/messages';

	const segmentLabels: Record<string, () => string> = {
		dashboard: m.nav_dashboard,
		profile: m.nav_profile,
		settings: m.nav_settings,
		users: m.nav_adminUsers,
		roles: m.nav_adminRoles,
		jobs: m.nav_adminJobs,
		'oauth-providers': m.nav_adminOAuthProviders,
		audit: m.nav_adminAudit
	};

	const segmentHrefs: Record<string, string> = {
		dashboard: resolve(routes.dashboard),
		profile: resolve(routes.profile),
		settings: resolve(routes.settings),
		users: resolve(adminRoutes.users.path),
		roles: resolve(adminRoutes.roles.path),
		jobs: resolve(adminRoutes.jobs.path),
		'oauth-providers': resolve(adminRoutes.oauthProviders.path),
		audit: resolve(adminRoutes.audit.path)
	};

	interface Crumb {
		label: string;
		href?: string;
	}

	let isDetailPage = $derived.by(() => {
		const segments = page.url.pathname.split('/').filter(Boolean);
		const meaningful = segments.filter((s) => s !== 'admin');
		return meaningful.length > 1;
	});

	let crumbs = $derived.by((): Crumb[] => {
		const pathname = page.url.pathname;
		const segments = pathname.split('/').filter(Boolean);

		// Filter out "admin" - it's not a navigable page
		const meaningful = segments.filter((s) => s !== 'admin');

		const result: Crumb[] = [];
		for (let i = 0; i < meaningful.length; i++) {
			const segment = meaningful[i];
			if (!segment) continue;
			const isLast = i === meaningful.length - 1;
			const labelFn = segmentLabels[segment];

			if (labelFn) {
				if (isLast) {
					result.push({ label: labelFn() });
				} else {
					result.push({ label: labelFn(), href: segmentHrefs[segment] });
				}
			} else if (isLast && breadcrumbState.dynamicLabel) {
				result.push({ label: breadcrumbState.dynamicLabel });
			} else if (isLast) {
				result.push({ label: segment });
			}
		}

		return result;
	});
</script>

<!-- Breadcrumbs only below a section (detail pages). On a section page the trail would only
     repeat the page title, so nothing renders and the page heading stands alone. -->
{#if isDetailPage}
	{#key page.url.pathname}
		<Breadcrumb.Root
			class="mb-3 motion-safe:duration-200 motion-safe:animate-in motion-safe:fade-in sm:mb-4"
		>
			<Breadcrumb.List>
				{#each crumbs as crumb, i (crumb.href ?? crumb.label)}
					<Breadcrumb.Item class="min-w-0">
						{#if crumb.href}
							<Breadcrumb.Link
								href={crumb.href}
								class="inline-flex items-center pointer-coarse:min-h-11 pointer-coarse:min-w-11"
							>
								{crumb.label}
							</Breadcrumb.Link>
						{:else}
							<Breadcrumb.Page class="truncate">{crumb.label}</Breadcrumb.Page>
						{/if}
					</Breadcrumb.Item>
					{#if i < crumbs.length - 1}
						<Breadcrumb.Separator />
					{/if}
				{/each}
			</Breadcrumb.List>
		</Breadcrumb.Root>
	{/key}
{/if}
