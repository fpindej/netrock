import {
	History,
	LayoutDashboard,
	ShieldCheck,
	SlidersHorizontal,
	Sparkles,
	Users,
	type LucideIcon
} from '@lucide/svelte';
import type { WorkspaceAccess } from '#lib/types';
import * as m from '#lib/paraglide/messages';

export interface WorkspaceLink {
	label: () => string;
	icon: LucideIcon;
	path: `t/${string}`;
	active: boolean;
	panel?: boolean;
}

/** One list for the rail, drawer and search. Only local authority can add workspace links. */
export function workspaceLinks(
	workspace: WorkspaceAccess | undefined,
	url: Pick<URL, 'pathname' | 'hash'> & { searchParams: Pick<URLSearchParams, 'get'> },
	assistant?: { available: boolean; tenantId?: string; tabOpen: boolean },
	renderedView?: string
): WorkspaceLink[] {
	if (!workspace) return [];
	const base = `t/${workspace.tenantId}` as const;
	const overview = url.pathname === '/' + base;
	const local = overview || url.pathname.startsWith('/' + base + '/');
	if (!local && url.pathname.startsWith('/t/')) return [];
	// A denied query can render Overview even if the request asked for an owner view.
	const view = overview ? (renderedView ?? url.searchParams.get('view')) : null;
	const links: WorkspaceLink[] = [];
	if (workspace.canManageMembers)
		links.push({
			label: m.workspace_members,
			icon: Users,
			path: `${base}?view=members`,
			active: view === 'members'
		});
	if (workspace.canManageMembers || workspace.permissions.includes('roles.view'))
		links.push({
			label: m.nav_workspaceRoles,
			icon: ShieldCheck,
			path: `${base}#workspace-roles`,
			active: overview && (!view || view === 'overview') && url.hash === '#workspace-roles'
		});
	if (workspace.isOwner)
		links.push(
			{
				label: m.workspace_policy_title,
				icon: SlidersHorizontal,
				path: `${base}?view=assistant`,
				active: view === 'assistant'
			},
			{
				label: m.workspace_audit_title,
				icon: History,
				path: `${base}?view=audit`,
				active: view === 'audit'
			}
		);
	if (assistant?.available && (local || assistant.tenantId === workspace.tenantId))
		links.push({
			label: m.nav_assistant,
			icon: Sparkles,
			path: `${base}/assistant`,
			active: url.pathname === '/' + base + '/assistant',
			panel: !assistant.tabOpen
		});
	links.unshift({
		label: m.workspace_overview,
		icon: LayoutDashboard,
		path: base,
		active: overview && !links.some((item) => item.active)
	});
	return links;
}
