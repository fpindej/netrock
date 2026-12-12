import type { Component } from 'svelte';
import { Clock, KeyRound, Shield, Users, type IconProps } from '@lucide/svelte';
import type { AdminRouteKey } from '$lib/config';
import * as m from '$lib/paraglide/messages';

/** How an admin page is shown in the sidebar and the command palette. */
interface AdminPageNav {
	label: () => string;
	icon: Component<IconProps>;
}

/**
 * Label and icon of every admin page, shared by the sidebar and the command palette so both list
 * the same entries. Keyed by the `adminRoutes` registry: a page added there fails the type check
 * until it has an entry here.
 */
export const adminPageNav: Record<AdminRouteKey, AdminPageNav> = {
	users: { label: m.nav_adminUsers, icon: Users },
	roles: { label: m.nav_adminRoles, icon: Shield },
	jobs: { label: m.nav_adminJobs, icon: Clock },
	oauthProviders: { label: m.nav_adminOAuthProviders, icon: KeyRound }
};
