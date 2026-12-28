import {
	Clock,
	Building2,
	KeyRound,
	ScrollText,
	Shield,
	Sparkles,
	Users,
	type LucideIcon
} from '@lucide/svelte';
import type { AdminRouteKey } from '#lib/config';
import * as m from '#lib/paraglide/messages';

/** How an admin page is shown in the sidebar and the command palette. */
interface AdminPageNav {
	label: () => string;
	icon: LucideIcon;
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
	oauthProviders: { label: m.nav_adminOAuthProviders, icon: KeyRound },
	audit: { label: m.nav_adminAudit, icon: ScrollText },
	workspaces: { label: m.nav_workspaceDirectory, icon: Building2 },
	assistant: { label: m.nav_adminAssistant, icon: Sparkles }
};
