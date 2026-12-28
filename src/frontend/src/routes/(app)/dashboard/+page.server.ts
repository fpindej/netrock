import { redirect } from '@sveltejs/kit';
import { createApiClient } from '#lib/api';
import { isWorkspaceId } from '#lib/server/workspaces.ts';
import type { OwnerOffer, WorkspaceInvitation } from '#lib/types';
import type { PageServerLoad } from './$types';

function validInbox<T extends OwnerOffer | WorkspaceInvitation>(
	items: (T | null)[] | undefined,
	valid: (item: T) => boolean
): items is T[] {
	return (
		Array.isArray(items) &&
		items.every(
			(item) =>
				item !== null &&
				isWorkspaceId(item.id) &&
				isWorkspaceId(item.tenantId) &&
				typeof item.expiresAt === 'string' &&
				Number.isFinite(Date.parse(item.expiresAt)) &&
				valid(item)
		) &&
		new Set(items.map((item) => item?.id)).size === items.length
	);
}

/** One unavailable inbox must leave the other and the rest of Home usable. */
export const load: PageServerLoad = async ({ fetch, parent, url }) => {
	const { user, singleWorkspace } = await parent();
	if (singleWorkspace && !url.searchParams.has('account')) {
		redirect(303, `/t/${singleWorkspace.tenantId}`);
	}
	if (!user.emailConfirmed) return { ownerOffers: [], invitations: [] };
	const api = createApiClient(fetch, url.origin);
	const [ownership, membership] = await Promise.all([
		api.GET('/api/v1/account/workspaces/owner-offers').catch(() => null),
		api.GET('/api/v1/account/workspaces/invitations').catch(() => null)
	]);
	const owners = ownership?.data;
	const invites = membership?.data;
	return {
		ownerOffers:
			ownership?.response.ok &&
			validInbox<OwnerOffer>(
				owners,
				(o) =>
					typeof o.name === 'string' &&
					!!o.name.trim() &&
					typeof o.isRecovery === 'boolean' &&
					typeof o.isTransfer === 'boolean' &&
					!(o.isRecovery && o.isTransfer)
			)
				? owners
				: null,
		invitations:
			membership?.response.ok &&
			validInbox<WorkspaceInvitation>(
				invites,
				(i) =>
					typeof i.workspaceName === 'string' &&
					!!i.workspaceName.trim() &&
					(i.roleId === null
						? i.roleName === null
						: isWorkspaceId(i.roleId) && typeof i.roleName === 'string' && !!i.roleName.trim())
			)
				? invites
				: null
	};
};
