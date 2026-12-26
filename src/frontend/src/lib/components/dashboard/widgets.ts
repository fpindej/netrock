import type { Component } from 'svelte';
import { adminRoutes } from '#lib/config';
import { hasAnyPermission, hasPermission } from '#lib/utils/permissions.ts';
import type { User } from '#lib/types';
import type { DashboardResources } from './resources';
import ActivityWidget from './ActivityWidget.svelte';
import AdministrationWidget from './AdministrationWidget.svelte';
import AuditWidget from './AuditWidget.svelte';
import JobsWidget from './JobsWidget.svelte';
import NextStepsWidget from './NextStepsWidget.svelte';

/** Props every dashboard widget receives. */
export interface DashboardWidgetProps {
	user: User;
	resources: DashboardResources;
}

/** Columns a widget spans: one, or two from the tablet breakpoint up. */
export type DashboardWidgetSpan = 1 | 2;

/** A widget slot on the dashboard grid. */
export interface DashboardWidgetDefinition {
	id: string;
	component: Component<DashboardWidgetProps>;
	span: DashboardWidgetSpan;
	/** Whether the user sees the widget. Derive it from permissions, never role names. */
	visible: (user: User) => boolean;
}

/**
 * Every widget in display order. The grid packs them densely, so adding or removing a widget is
 * one entry here and never a layout change.
 */
export const DASHBOARD_WIDGETS: readonly DashboardWidgetDefinition[] = [
	{ id: 'next-steps', component: NextStepsWidget, span: 2, visible: () => true },
	{ id: 'activity', component: ActivityWidget, span: 1, visible: () => true },
	{
		id: 'administration',
		component: AdministrationWidget,
		span: 1,
		visible: (user) =>
			hasAnyPermission(user, [adminRoutes.users.permission, adminRoutes.roles.permission])
	},
	{
		id: 'jobs',
		component: JobsWidget,
		span: 2,
		visible: (user) => hasPermission(user, adminRoutes.jobs.permission)
	},
	{
		id: 'audit',
		component: AuditWidget,
		span: 2,
		visible: (user) => hasPermission(user, adminRoutes.audit.permission)
	}
];

/** The widgets the user sees, in display order. */
export function getVisibleWidgets(user: User): DashboardWidgetDefinition[] {
	return DASHBOARD_WIDGETS.filter((widget) => widget.visible(user));
}
