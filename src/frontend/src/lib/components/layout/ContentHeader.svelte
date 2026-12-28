<script lang="ts">
	import * as Breadcrumb from '#lib/components/ui/breadcrumb';
	import { afterNavigate } from '$app/navigation';
	import { page } from '$app/state';
	import { resolve } from '$app/paths';
	import { getUserDisplayName } from '#lib/utils/users.ts';
	import { jobLabel } from '#lib/utils/jobs.ts';
	import { adminRoutes } from '#lib/config';
	import * as m from '#lib/paraglide/messages';

	/**
	 * Sections that have detail pages below them. The trail renders only on a detail page, so only
	 * the section it links back to needs an entry; the page itself is the dynamic label.
	 */
	const sections: Record<string, { label: () => string; href: string }> = {
		users: { label: m.nav_adminUsers, href: resolve(adminRoutes.users.path) },
		roles: { label: m.nav_adminRoles, href: resolve(adminRoutes.roles.path) },
		jobs: { label: m.nav_adminJobs, href: resolve(adminRoutes.jobs.path) }
	};

	// Keep the list filters local to this navigation. Never accept a return URL from the address bar.
	let listSearch = $state('');
	afterNavigate(({ from, to }) => {
		if (from?.url.pathname === to?.url.pathname) return;
		const section = Object.values(sections).find(({ href }) =>
			to?.url.pathname.startsWith(href + '/')
		);
		if (!section || !from) listSearch = '';
		else if (from.url.pathname === section.href) listSearch = from.url.search;
		else if (!from.url.pathname.startsWith(section.href + '/')) listSearch = '';
	});

	interface Crumb {
		label: string;
		href?: string;
	}

	// "admin" is a grouping prefix, not a page.
	let segments = $derived(
		page.url.pathname.split('/').filter((segment) => segment && segment !== 'admin')
	);

	let crumbs = $derived.by((): Crumb[] => {
		if (segments.length < 2) return [];
		const result: Crumb[] = [];
		for (const segment of segments.slice(0, -1)) {
			const section = sections[segment];
			if (section)
				result.push({
					label: section.label(),
					href: section.href + listSearch
				});
		}
		const last = segments.at(-1) ?? '';
		// Use the same response as the heading, including during server rendering.
		const { adminUser, role, job } = page.data;
		const label = adminUser
			? getUserDisplayName(adminUser)
			: (role?.name ?? (job ? jobLabel(job.id) : last));
		result.push({ label });
		return result;
	});
</script>

<!-- Breadcrumbs only below a section (detail pages). On a section page the trail would only
     repeat the page title, so nothing renders and the page heading stands alone. -->
{#if crumbs.length > 0}
	<Breadcrumb.Root class="workspace-canvas mb-3 sm:mb-4">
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
{/if}
