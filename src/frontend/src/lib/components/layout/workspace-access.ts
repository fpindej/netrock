import { refreshAll } from '$app/navigation';
import { browserClient } from '#lib/api';
import type { WorkspaceAccess } from '#lib/types';

/** A change invalidates the whole rendered page. Never install grants from a background read. */
export function watchWorkspace(workspace: WorkspaceAccess, invalidate: () => void) {
	const lifetime = new AbortController();
	let checking = false;
	async function check() {
		if (checking || document.hidden) return;
		checking = true;
		try {
			const { response, data } = await browserClient.GET('/api/v1/t/{tenantId}/authority', {
				params: { path: { tenantId: workspace.tenantId } },
				cache: 'no-store',
				signal: AbortSignal.any([lifetime.signal, AbortSignal.timeout(8000)])
			});
			if (
				response.ok &&
				data?.tenantId === workspace.tenantId &&
				data.membershipId === workspace.membershipId &&
				data.isOwner === workspace.isOwner &&
				data.canManageMembers === workspace.canManageMembers &&
				typeof data.name === 'string' &&
				data.name.trim() &&
				Array.isArray(data.permissions) &&
				data.permissions.length === workspace.permissions.length &&
				workspace.permissions.every((permission) => data.permissions.includes(permission))
			) {
				if (data.name !== workspace.name && !lifetime.signal.aborted) void refreshAll();
				return;
			}
		} catch {
			// A failed recheck cannot keep protected content on screen.
		} finally {
			checking = false;
		}
		if (!lifetime.signal.aborted) invalidate();
	}
	window.addEventListener('focus', check, { signal: lifetime.signal });
	document.addEventListener('visibilitychange', check, { signal: lifetime.signal });
	const timer = setInterval(check, 30000);
	return () => {
		lifetime.abort();
		clearInterval(timer);
	};
}
