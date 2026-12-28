import type { PermissionGridGroup } from '#lib/components/common';
import * as m from '#lib/paraglide/messages';

/** Headings for the workspace permission families this client knows, by key prefix. */
const FAMILIES = new Map<string, () => string>([
	['workspace', () => m.workspace_members()],
	['roles', () => m.workspace_roles_group_roles()],
	['assistant', () => m.workspace_roles_group_assistant()]
]);

/**
 * Groups workspace permission keys under headed families, for the shared permission grid.
 *
 * Only the keys given are grouped: pass the workspace's `grantablePermissions` to edit and the
 * role's own `permissions` to inspect, never a catalog of this client's own. Keys keep their
 * given order (the server's ordinal order) and families appear in the order their first key does.
 * A key of an unknown family is kept, under a trailing "Other" group, so nothing the server sends
 * is hidden. Duplicates are dropped.
 */
export function groupWorkspacePermissions(codes: readonly string[]): PermissionGridGroup[] {
	const known = new Map<string, PermissionGridGroup>();
	const other: string[] = [];
	for (const code of new Set(codes)) {
		const dot = code.indexOf('.');
		const heading = dot > 0 ? FAMILIES.get(code.slice(0, dot)) : undefined;
		if (!heading) {
			other.push(code);
			continue;
		}
		const family = code.slice(0, dot);
		const group = known.get(family);
		if (group) group.permissions.push(code);
		else known.set(family, { category: heading(), permissions: [code] });
	}
	const groups = [...known.values()];
	if (other.length) groups.push({ category: m.workspace_roles_group_other(), permissions: other });
	return groups;
}
