import { createApiClient } from '#lib/api';
import { isWorkspaceId } from '#lib/server/workspaces.ts';
import type { OwnerOffer } from '#lib/types';
import type { PageServerLoad } from './$types';

/** An inbox outage must leave account settings and the rest of Home usable. */
export const load: PageServerLoad = async ({ fetch, parent, url }) => {
	const { user } = await parent();
	if (!user.emailConfirmed) return { ownerOffers: [] };
	const result = await createApiClient(fetch, url.origin)
		.GET('/api/v1/account/workspaces/owner-offers')
		.catch(() => null);
	const offers = result?.data;
	if (
		!result?.response.ok ||
		!Array.isArray(offers) ||
		!offers.every(
			(o: OwnerOffer | null) =>
				o !== null &&
				isWorkspaceId(o.id) &&
				isWorkspaceId(o.tenantId) &&
				typeof o.name === 'string' &&
				o.name.trim() &&
				typeof o.isRecovery === 'boolean' &&
				typeof o.isTransfer === 'boolean' &&
				!(o.isRecovery && o.isTransfer) &&
				typeof o.expiresAt === 'string' &&
				Number.isFinite(Date.parse(o.expiresAt))
		) ||
		new Set(offers.map((o) => o.id)).size !== offers.length
	)
		return { ownerOffers: null };
	return { ownerOffers: offers };
};
